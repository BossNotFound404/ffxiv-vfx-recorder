using System.Diagnostics;
using System.Text;
using System.Text.Json;
using RoundTableStudio;
using static RoundTableStudio.FanSequenceBridge;

namespace VfxRecorder;

internal static class PresetFrameSampler
{
    internal const string DrawIdentitySuffix = ":draw-identity";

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

    private static (FanSequenceRequest Request, bool DrawIdentity)? ReadPresetReady(FanProbeSession session)
    {
        var ready = ReadReady(session);
        return ready is { } value ? (value.Request, ReadFlag(value.Notice, "drawIdentitySupported")) : null;
    }

    private static async Task<(FanSequenceRequest Request, bool DrawIdentity)> WaitForShotAsync(FanProbeSession session, int lastShot,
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

    private static int ReadPresent(FanSequenceRequest request, string command, bool drawIdentity, int previous)
    {
        // Generic reports do not repeat the token. The native reader preserves the exclusive arm
        // and publishes a new report atomically at its shot-specific path.
        if (!Encoding.ASCII.GetString(ReadFile(request.ArmPath, 64)).Equals(command, StringComparison.Ordinal) ||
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

        int draws = ReadInt(frame, "drawCount"), indexed = ReadInt(frame, "drawIndexedCount");
        if (draws < 0 || indexed < 0 || ReadInt(frame, "detailRowsDropped") != 0 ||
            (long)draws + indexed != events.GetArrayLength())
            throw new InvalidDataException("单帧绘制明细有缺失，无法用于此组对照。请重新采样。");
        return present;
    }
}
