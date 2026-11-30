using System.Diagnostics;
using System.Text;
using System.Text.Json;
using RoundTableStudio;
using static RoundTableStudio.FanSequenceBridge;

namespace VfxRecorder;

internal static class PresetFrameSampler
{
    internal const string DrawIdentitySuffix = ":draw-identity";
    internal const string PairMode = "draw_pair_rt0";
    internal const string MultiMode = "draw_multi_key_rt0";
    internal static bool IsDrawKey(string? key) => key is { Length: 16 } && key.All(ch => ch is >= '0' and <= '9' or >= 'a' and <= 'f');

    internal static async Task<string?> CapturePairAsync(FanProbeSession session, int ordinal, int lastShot,
        CancellationToken cancellation, bool requestPacket = false, string? key = null, Action<JsonElement>? onNotice = null)
    {
        var (request, _) = await WaitForShotAsync(session, lastShot, cancellation).ConfigureAwait(false);
        var ready = ReadReady(session);
        if (ready == null || ready.Value.Request != request) throw new IOException("采集镜头已切换。");
        onNotice?.Invoke(ready.Value.Notice);
        string? selectedKey = IsDrawKey(key) && ReadFlag(ready.Value.Notice, "drawKeySupported") ? key : null;
        if (!ReadFlag(ready.Value.Notice, "drawPairSupported") || selectedKey == null &&
            (ordinal < 1 || ordinal > ReadInt(ready.Value.Notice, "drawPairMaxOrdinal"))) return null;
        bool packet = requestPacket && ReadFlag(ready.Value.Notice, "drawPairPacketSupported");
        string mode = (selectedKey == null ? "draw-pair" : "draw-key") + (packet ? "-packet" : "");
        string command = $"{request.Token}:{mode}:{selectedKey ?? ordinal.ToString(System.Globalization.CultureInfo.InvariantCulture)}";
        cancellation.ThrowIfCancellationRequested();
        WriteArmFile(request, command, false);
        await AwaitReportFileAsync(request, TimeSpan.FromSeconds(15), cancellation).ConfigureAwait(false);
        cancellation.ThrowIfCancellationRequested();
        ReadPresent(request, command, false, 0, ordinal, packet, selectedKey);
        return request.Report;
    }

    internal static async Task<string?> CaptureConditionalAsync(FanProbeSession session, string key, int previousShot,
        int previousPresent, Action<FanSequenceRequest> onArm, CancellationToken token, bool stencil = false)
    {
        if (!IsDrawKey(key) || key == "0000000000000000") throw new InvalidDataException("缺少已实测的绘制标识。");
        var (request, _) = await WaitForShotAsync(session, previousShot, token).ConfigureAwait(false);
        if (ReadReady(session) is not { } ready || ready.Request != request) throw new IOException("采集镜头已切换。");
        if (!FrozenInputsDiagnostic.Supported(ready.Notice,stencil)) return null;
        string command = $"{request.Token}:draw-key-{(stencil ? "stencil" : "conditional")}:{key}";
        token.ThrowIfCancellationRequested();
        WriteArmFile(request, command, false);
        onArm(request);
        await AwaitReportFileAsync(request, TimeSpan.FromSeconds(35), token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        ReadPresent(request, command, false, previousPresent, pairOrdinal: 1, key: key, conditional: true, stencil: stencil);
        return request.Report;
    }

    internal static async Task<string[]> CaptureAsync(FanProbeSession session, int count, Action<int> onSample,
        CancellationToken cancellation)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(count);
        ArgumentNullException.ThrowIfNull(onSample);
        var reports = new string[count];
        int lastShot = 0, lastPresent = 0;
        for (int i = 0; i < count; i++)
        {
            // Vary the interval so a looping particle is sampled at different phases.
            if (i != 0) await Task.Delay(Random.Shared.Next(110, 480), cancellation).ConfigureAwait(false);
            var expected = await WaitForShotAsync(session, lastShot, cancellation).ConfigureAwait(false);
            var (request, drawIdentity) = expected;
            cancellation.ThrowIfCancellationRequested();
            if (ReadPresetReady(session) != expected)
                throw new InvalidOperationException("采集扩展已切换镜头，请重新采样。");
            string command = drawIdentity ? request.Token + DrawIdentitySuffix : request.Token;
            WriteArmFile(request, command, false);

            // Both single-frame requests are consumed by the addon at the next capture interval.
            try
            {
                await AwaitReportFileAsync(request, TimeSpan.FromSeconds(15), cancellation).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                throw new TimeoutException($"等候第 {i + 1} 份单帧报告超时。请确认游戏正在绘制。{request.Report}");
            }
            cancellation.ThrowIfCancellationRequested();
            lastPresent = ReadPresent(request, command, drawIdentity, lastPresent);
            lastShot = request.Shot;
            reports[i] = request.Report;
            onSample(i + 1);
        }
        return reports;
    }

    internal static async Task<string?> CaptureMultiAsync(FanProbeSession session, string[] keys, int previousShot, int previousPresent,
        Action<string> onArmed, CancellationToken token)
    {
        if (keys.Length is < 2 or > 3 || keys.Any(k => !IsDrawKey(k) || k == "0000000000000000") ||
            keys.Distinct().Count() != keys.Length) throw new InvalidDataException("同帧请求的绘制标识无效。");
        var (request, _) = await WaitForShotAsync(session, previousShot, token).ConfigureAwait(false);
        var ready = ReadReady(session);
        if (ready == null || ready.Value.Request != request) throw new IOException("采集镜头已切换。");
        var notice = ready.Value.Notice;
        if (!ReadFlag(notice, "drawMultiKeySupported") || ReadInt(notice, "drawMultiKeyMaxKeys") != 3 ||
            ReadInt(notice, "drawMultiKeyMaxPairs") != 4) return null;
        bool packets = ReadFlag(notice, "drawPairPacketSupported");
        string command = request.Token + (packets ? ":draw-keys-packet:" : ":draw-keys:") + string.Join(',', keys);
        token.ThrowIfCancellationRequested();
        WriteArmFile(request, command, false);
        onArmed(request.Report);
        await AwaitReportFileAsync(request, TimeSpan.FromSeconds(15), token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        ReadPresent(request, command, false, previousPresent, multiKeys: keys, packet: packets);
        return request.Report;
    }

    private static (FanSequenceRequest Request, bool DrawIdentity)? ReadPresetReady(FanProbeSession session)
    {
        var ready = ReadReady(session);
        return ready is { } value ? (value.Request, ReadFlag(value.Notice, "drawIdentitySupported")) : null;
    }

    internal static async Task<(FanSequenceRequest Request, bool DrawIdentity)> WaitForShotAsync(FanProbeSession session, int lastShot,
        CancellationToken cancellation)
    {
        var timer = Stopwatch.StartNew();
        do
        {
            cancellation.ThrowIfCancellationRequested();
            if (ReadPresetReady(session) is { } ready && ready.Request.Shot > lastShot) return ready;
            await Task.Delay(PollDelay, cancellation).ConfigureAwait(false);
        } while (timer.Elapsed < ReadyTimeout);
        throw new TimeoutException($"采集扩展尚未为本次游戏发布新的单帧镜头。请确认游戏正在绘制。{session.Directory}");
    }

    private static int ReadPresent(FanSequenceRequest request, string command, bool drawIdentity, int previous, int pairOrdinal = 0,
        bool packet = false, string? key = null, string[]? multiKeys = null, bool conditional = false, bool stencil = false)
    {
        // Generic reports do not repeat the token. The native reader preserves the exclusive arm
        // and publishes a new report atomically at its shot-specific path.
        if (!Encoding.ASCII.GetString(ReadFile(request.ArmPath, 128)).Equals(command, StringComparison.Ordinal) ||
            File.GetLastWriteTimeUtc(request.Report) < File.GetLastWriteTimeUtc(request.ArmPath))
            throw new InvalidDataException("单帧报告的时间或请求令牌与本次采样不符。");

        using var json = JsonDocument.Parse(ReadFile(request.Report, 32 * 1024 * 1024));
        var frame = json.RootElement;
        int present = ReadInt(frame, "present");
        if (!MatchesSession(frame, request.Session, request.Shot) || present <= previous ||
            ReadString(frame, "api") != "D3D11" || ReadString(frame, "captureMode") != "manual" ||
            ReadString(frame, "configurationSource") != "sidecar" || frame.TryGetProperty("fanCast", out _) ||
            !frame.TryGetProperty("events", out var events) || events.ValueKind != JsonValueKind.Array)
            throw new InvalidDataException("单帧绘制报告与本次游戏、镜头或采样顺序不符。");
        if (drawIdentity && (!PresetDrawIdentity.HasVersion(frame) || PresetDrawIdentity.ReadSession(frame) == null ||
            ReadString(frame, "drawIdentityStatus") is not ("complete" or "incomplete")))
            throw new InvalidDataException("采集扩展返回的绘制身份版本或会话无效。请更新配套扩展并重启游戏。");
        if (pairOrdinal != 0 && (ReadString(frame, "pixelCaptureMode") != PairMode ||
            !frame.TryGetProperty("drawPair", out var pair) || (key == null
                ? ReadInt(pair, "requestedOrdinal") != pairOrdinal || ReadString(pair, "requestedKey") != null
                : ReadString(pair, "requestedKey") != key || !pair.TryGetProperty("requestedOrdinal", out var selectedOrdinal) ||
                    selectedOrdinal.ValueKind != JsonValueKind.Null) ||
            ReadFlag(pair, "packetRequested") != packet || ReadFlag(pair, "conditionalPacketRequested") != conditional ||
            ReadFlag(pair, "stencilDiagnosticRequested") != stencil))
            throw new InvalidDataException("单笔报告与请求的绘制序号或采样模式不符。");
        if (multiKeys != null && (ReadString(frame, "pixelCaptureMode") != MultiMode || !frame.TryGetProperty("drawMulti", out var multi) ||
            ReadInt(multi, "version") != 1 || !multi.TryGetProperty("requestedKeys", out var keys) || keys.ValueKind != JsonValueKind.Array ||
            !keys.EnumerateArray().Select(v => v.GetString()).SequenceEqual(multiKeys) ||
            !multi.TryGetProperty("packetRequested", out var flag) || flag.ValueKind != (packet ? JsonValueKind.True : JsonValueKind.False)))
            throw new InvalidDataException("同帧报告的绘制标识或模式与本次请求不符。");

        int draws = ReadInt(frame, "drawCount"), indexed = ReadInt(frame, "drawIndexedCount");
        if (multiKeys == null && (draws < 0 || indexed < 0 || ReadInt(frame, "detailRowsDropped") != 0 ||
            (long)draws + indexed != events.GetArrayLength()))
            throw new InvalidDataException("单帧绘制明细有缺失，无法用于此组对照。请重新采样。");
        return present;
    }
}
