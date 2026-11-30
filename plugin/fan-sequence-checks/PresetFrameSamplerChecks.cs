using System.Text;
using System.Text.Json;
using RoundTableStudio;
using VfxRecorder;

internal static class PresetFrameSamplerChecks
{
    internal static async Task RunAsync(string folder)
    {
        var root = Directory.CreateDirectory(Path.Combine(folder, "单帧自检"));
        FanProbeSession Session(string name) => new(27413, DateTime.UtcNow.AddMinutes(-2),
            root.CreateSubdirectory(name).FullName);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));

        var session = Session("轮换");
        var stale = Ready(session, 1);
        Complete(stale, 15);
        Ready(session with { ProcessId = 123 }, 22);
        var frames = new[] { Ready(session, 2), Shot(session, 3), Shot(session, 4) };
        var progress = new List<int>();
        var capture = PresetFrameSampler.CaptureAsync(session, 3, progress.Add, timeout.Token);
        foreach (var frame in frames)
        {
            if (frame.Shot > 2) PublishReady(frame);
            await WaitArm(frame, timeout.Token);
            Require(File.ReadAllBytes(frame.ArmPath).SequenceEqual(Encoding.ASCII.GetBytes(frame.Token)),
                "Generic capture must publish only the native notice token.");
            Complete(frame, frame.Shot * 23);
        }
        Require((await capture).SequenceEqual(frames.Select(frame => frame.Report)) &&
            progress.SequenceEqual([1, 2, 3]), "Expected three ordered, newly completed samples.");
        Require(!File.Exists(stale.ArmPath), "A completed shot was reused.");

        var identity = Ready(Session("绘制身份"), 1, drawIdentity: true);
        var captureIdentity = PresetFrameSampler.CaptureAsync(identity.Session, 1, _ => { }, timeout.Token);
        await WaitArm(identity, timeout.Token);
        Require(File.ReadAllText(identity.ArmPath) == identity.Token + PresetFrameSampler.DrawIdentitySuffix,
            "Current add-on must receive the identity request token suffix.");
        Complete(identity, 25, identityStatus: "incomplete");
        Require((await captureIdentity).SequenceEqual([identity.Report]),
            "A well-formed sample with incomplete identity should reach comparison for coarse fallback.");

        var wrongMode = Ready(Session("缺少绘制身份"), 1, drawIdentity: true);
        var wrongModeCapture = PresetFrameSampler.CaptureAsync(wrongMode.Session, 1, UnexpectedSample, timeout.Token);
        await WaitArm(wrongMode, timeout.Token);
        Complete(wrongMode, 26);
        await Reject<InvalidDataException>(() => wrongModeCapture);

        var busy = Ready(Session("并发"), 1);
        using var cancel = new CancellationTokenSource();
        var active = PresetFrameSampler.CaptureAsync(busy.Session, 2, UnexpectedSample, cancel.Token);
        await WaitArm(busy, timeout.Token);
        await Reject<InvalidOperationException>(() =>
            PresetFrameSampler.CaptureAsync(busy.Session, 1, UnexpectedSample, timeout.Token));
        cancel.Cancel();
        await Reject<OperationCanceledException>(() => active);
        Require(File.ReadAllText(busy.ArmPath) == busy.Token, "A second caller or cancellation replaced the arm.");
        var next = Ready(busy.Session, 2);
        Require(!File.Exists(next.ArmPath), "Cancellation armed a subsequent shot.");

        var retired = Ready(Session("换镜头"), 1);
        var moved = PresetFrameSampler.CaptureAsync(retired.Session, 1, UnexpectedSample, timeout.Token);
        await WaitArm(retired, timeout.Token);
        var replacement = Ready(retired.Session, 2);
        await Reject<InvalidOperationException>(() => moved);
        Require(!File.Exists(replacement.ArmPath), "Reading a retired shot should never claim its replacement.");

        var duplicate = Ready(Session("重复帧"), 1);
        var order = PresetFrameSampler.CaptureAsync(duplicate.Session, 2, _ => { }, timeout.Token);
        await WaitArm(duplicate, timeout.Token);
        Complete(duplicate, 41);
        var repeated = Ready(duplicate.Session, 2);
        await WaitArm(repeated, timeout.Token);
        Complete(repeated, 41);
        await Reject<InvalidDataException>(() => order);

        var invalid = Ready(Session("错误报告"), 1);
        var wrongReport = PresetFrameSampler.CaptureAsync(invalid.Session, 1, UnexpectedSample, timeout.Token);
        await WaitArm(invalid, timeout.Token);
        Complete(invalid with { Shot = 6 }, 31);
        await Reject<InvalidDataException>(() => wrongReport);

        var old = Ready(Session("旧文件"), 1);
        var oldReport = PresetFrameSampler.CaptureAsync(old.Session, 1, UnexpectedSample, timeout.Token);
        await WaitArm(old, timeout.Token);
        Complete(old, 26, oldReport: true);
        await Reject<InvalidDataException>(() => oldReport);

        var changed = Ready(Session("令牌被替换"), 1);
        var changedToken = PresetFrameSampler.CaptureAsync(changed.Session, 1, UnexpectedSample, timeout.Token);
        await WaitArm(changed, timeout.Token);
        File.WriteAllText(changed.ArmPath, Guid.NewGuid().ToString("N"));
        Complete(changed, 29);
        await Reject<InvalidDataException>(() => changedToken);

        var incomplete = Ready(Session("截断"), 1);
        var partial = PresetFrameSampler.CaptureAsync(incomplete.Session, 1, UnexpectedSample, timeout.Token);
        await WaitArm(incomplete, timeout.Token);
        Complete(incomplete, 55, dropped: 1);
        await Reject<InvalidDataException>(() => partial);

        await Reject<TimeoutException>(() =>
            PresetFrameSampler.CaptureAsync(Session("无准备信号"), 1, UnexpectedSample, timeout.Token));

        var keys = new[] { "1234567890123456", "abcdef1234567890" };
        var plan = new PresetBurst.Plan("0123456789abcdef0123456789abcdef",
            keys.Select((key, i) => new SamePresentGroup.Witness(i+1, key, 6, "", "", i+1, 1)).ToArray(), [], 1, 2);
        var legacy = Ready(Session("旧扩展四帧"), 2);
        await Reject<InvalidDataException>(() => PresetBurst.CaptureAsync(legacy.Session, plan, timeout.Token));
        Require(!File.Exists(legacy.ArmPath), "An older native add-on received a burst arm.");
        var burst = Shot(Session("连续四帧"), 2);
        Publish(burst.Report + ".ready.json", new {
            hostExecutable = FanProbeSession.Host, processId = burst.Session.ProcessId, configurationSource = "sidecar",
            sessionShot = burst.Shot, token = burst.Token, drawMultiBurstSupported = true, drawMultiBurstFrames = 4,
            drawPairPacketSupported = true, drawMultiKeySupported = true, drawMultiKeyMaxKeys = 3, drawMultiKeyMaxPairs = 4
        });
        var captureBurst = PresetBurst.CaptureAsync(burst.Session, plan, timeout.Token);
        await WaitArm(burst, timeout.Token);
        Require(File.ReadAllText(burst.ArmPath) == burst.Token + ":draw-keys-burst-packet:" + string.Join(',', keys),
            "The four-frame request lost its token or key order.");
        Complete(burst, 66);
        await Task.Delay(160, timeout.Token);
        Require(!captureBurst.IsCompleted, "A single report was mistaken for four sealed frames.");
        Publish(Path.Combine(burst.Session.Directory, "clip-" + burst.Token + ".failed.json"), new {
            schema = "same-present-clip-failure-v1", status = "incomplete", clipId = burst.Token,
            processId = burst.Session.ProcessId, firstPresent = 66, capturedFrames = 1, reason = "retired"
        });
        await Reject<InvalidDataException>(() => captureBurst);
    }

    private static FanSequenceRequest Shot(FanProbeSession session, int shot)
    {
        string suffix = shot > 1 ? $"-shot-{shot}" : "";
        return new(session, shot, Guid.NewGuid().ToString("N"), Path.Combine(session.Directory, session.Stem + suffix + ".json"));
    }

    private static FanSequenceRequest Ready(FanProbeSession session, int shot, bool drawIdentity = false)
    {
        var request = Shot(session, shot);
        PublishReady(request, drawIdentity);
        return request;
    }

    private static void PublishReady(FanSequenceRequest request, bool drawIdentity = false) => Publish(request.Report + ".ready.json", new
    {
        hostExecutable = FanProbeSession.Host, processId = request.Session.ProcessId,
        configurationSource = "sidecar", sessionShot = request.Shot, token = request.Token,
        drawIdentitySupported = drawIdentity ? true : (bool?)null,
    });

    private static void Complete(FanSequenceRequest request, int present, int dropped = 0, bool oldReport = false,
        string? identityStatus = null) => Publish(request.Report, new
    {
        api = "D3D11", hostExecutable = FanProbeSession.Host, captureMode = "manual", configurationSource = "sidecar",
        processId = request.Session.ProcessId, sessionShot = request.Shot, present, width = 1920, height = 1080,
        drawCount = 1 + dropped, drawIndexedCount = 0, deferredDrawsObserved = 0, detailRowsDropped = dropped,
        pixelCaptureMode = identityStatus == null ? null : PresetDrawIdentity.CaptureMode,
        drawIdentityVersion = identityStatus == null ? (int?)null : PresetDrawIdentity.Version,
        drawIdentitySession = identityStatus == null ? null : "0123456789abcdef0123456789abcdef",
        drawIdentityStatus = identityStatus,
        events = new[] { new { sequence = 1, type = "draw", elementCount = 6, instances = 1 } },
    }, oldReport);

    private static void Publish(string path, object value, bool oldReport = false)
    {
        string temp = path + ".writing";
        File.WriteAllBytes(temp, JsonSerializer.SerializeToUtf8Bytes(value));
        if (oldReport) File.SetLastWriteTimeUtc(temp, DateTime.UtcNow.AddMinutes(-3));
        File.Move(temp, path);
    }

    private static async Task WaitArm(FanSequenceRequest request, CancellationToken cancellation)
    {
        while (!File.Exists(request.ArmPath)) await Task.Delay(10, cancellation);
    }

    private static async Task Reject<T>(Func<Task> operation) where T : Exception
    {
        try { await operation(); }
        catch (T) { return; }
        throw new Exception($"Expected {typeof(T).Name}.");
    }

    private static void UnexpectedSample(int completed) => throw new Exception($"Unexpected sample {completed}.");
    private static void Require(bool ok, string reason)
    {
        if (!ok) throw new Exception(reason);
    }
}
