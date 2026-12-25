using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace RoundTableStudio;

internal sealed record TowerRecording(string Report, string Status, int FrameCount, string IndexSha256)
{
    internal bool CanExport => Status == "complete";
    internal bool ManualStop { get; init; }
    internal string? StopReason { get; init; }
}

internal static class TowerSequence
{
    internal const int Fps = 60;
    internal const int MinFrames = 2;
    internal const int MaxFrames = 900;
    internal const string Importer = "导入分摊塔序列.jsx";
    private const int IndexLimit = 4 * 1024 * 1024;
    private const string Asset = "vfx/omen/eff/m0119_trap_01t.avfx";
    private const string AssetSha256 = "84cac894154232a3c63c39282341160de63c130126919c25a178eb59038cbfc5";
    private const string Identification = "isolated_selected_preview_with_ordered_draw_signatures";

    internal static async Task<TowerRecording> RecordAsync(FanProbeSession session, int count, Action<string> requested,
        CancellationToken cancellation, bool autoStart = false, Action<SequenceSignal>? progress = null,
        Func<bool>? cancelRequested = null, bool manualStop = false, Func<bool>? stopRequested = null)
    {
        if (count is < MinFrames or > MaxFrames) throw new ArgumentOutOfRangeException(nameof(count));
        var timer = Stopwatch.StartNew();
        FanSequenceRequest? request;
        while ((request = FindReady(session, count, autoStart, manualStop)) == null)
        {
            if (timer.Elapsed >= FanSequenceBridge.ReadyTimeout)
                throw new InvalidOperationException($"采集扩展尚无可用的新镜头。{session.Directory}");
            await Task.Delay(FanSequenceBridge.PollDelay, cancellation).ConfigureAwait(false);
        }
        cancellation.ThrowIfCancellationRequested();
        if (FindReady(session, count, autoStart, manualStop) != request)
            throw new InvalidOperationException("采集扩展已切换镜头，请重新点击录制。");

        FanSequenceBridge.PublishRequestFile(request, manualStop ? "tower-manual60" : autoStart ? "tower-auto60" : "tower-ground-paced60", count);
        requested(request.Report);
        await FanSequenceBridge.AwaitReportFileAsync(request, FanSequenceBridge.ReportTimeout(autoStart), cancellation, progress, cancelRequested, stopRequested)
            .ConfigureAwait(false);
        return ReadCompleted(request, count);
    }

    internal static FanSequenceRequest? FindReady(FanProbeSession session, int count, bool autoStart, bool manualStop = false)
    {
        var ready = FanSequenceBridge.ReadReady(session);
        if (ready == null) return null;
        var (request, notice) = ready.Value;
        if (!FanSequenceBridge.ReadFlag(notice, "towerGroundPaced60Supported") ||
            FanSequenceBridge.ReadInt(notice, "towerGroundPaced60MaxFrames") < count)
            throw new InvalidOperationException("当前采集扩展未启用 m0119 分摊塔录制，或不支持所选帧数。");
        if (autoStart && !FanSequenceBridge.SupportsAutoStart(notice, "towerAutoStartSupported"))
            throw new InvalidOperationException("当前采集扩展不支持等待分摊塔出现。请更新配套扩展，或选择「立即录一段」。");
        if (manualStop && (autoStart || !FanSequenceBridge.ReadFlag(notice, "towerManualStopSupported")))
            throw new InvalidOperationException("当前采集扩展不支持手动录制分摊塔。请更新配套扩展并重启游戏，或选择「立即录一段」。");
        return request with { AutoStart = autoStart, RequestedFrames = count, ManualStop = manualStop,
            Reference = FanSequenceBridge.WantsReference(notice, manualStop),
            Stage = FanSequenceBridge.WantsStage(notice, manualStop),
            Continuous = FanSequenceBridge.WantsContinuous(notice, manualStop) };
    }

    internal static TowerRecording ReadCompleted(FanSequenceRequest request, int count)
    {
        byte[] bytes = FanSequenceBridge.ReadFile(request.Report, IndexLimit);
        using var document = JsonDocument.Parse(bytes);
        var report = document.RootElement;
        if (FanSequenceBridge.ReadString(report, "schema") != "tower-native-operation-sequence-v1" ||
            !FanSequenceBridge.MatchesSession(report, request.Session, request.Shot) ||
            !FanSequenceBridge.MatchesStart(report, request) || count is < MinFrames or > MaxFrames ||
            FanSequenceBridge.ReadString(report, "requestToken") != request.Token ||
            FanSequenceBridge.ReadInt(report, "requestedFrames") != count ||
            FanSequenceBridge.ReadString(report, "asset") != Asset ||
            FanSequenceBridge.ReadString(report, "assetSha256") != AssetSha256 ||
            FanSequenceBridge.ReadString(report, "assetIdentification") != Identification ||
            FanSequenceBridge.ReadString(report, "samplingMode") != FanSequenceBridge.PacedSamplingMode ||
            FanSequenceBridge.ReadString(report, "captureExtent") != "full_target")
            throw new InvalidDataException("收到的分摊塔索引与本次采集请求不符。");

        string? status = FanSequenceBridge.ReadString(report, "status");
        int observed = FanSequenceBridge.ReadInt(report, "observedFrames");
        if (string.IsNullOrWhiteSpace(status) || status.Length > 128 || observed < 0 || observed > count ||
            !report.TryGetProperty("frames", out var frames) || frames.ValueKind != JsonValueKind.Array ||
            frames.GetArrayLength() > observed)
            throw new InvalidDataException("收到的分摊塔索引帧数或状态无效。");

        if (status == "complete")
        {
            if (!FanSequenceBridge.CompletedFrameCountMatches(report, request, observed, frames.GetArrayLength()) ||
                FanSequenceBridge.ReadInt(report, "faultPresent") != 0)
                throw new InvalidDataException("分摊塔索引的帧数或完成状态不一致。");
            for (int i = 0; i < observed; i++)
            {
                var frame = frames[i];
                string filename = FormattableString.Invariant($"{Path.GetFileName(request.Report)}.frame-{i}.fanop");
                int size = FanSequenceBridge.ReadInt(frame, "bytes");
                if (FanSequenceBridge.ReadInt(frame, "index") != i ||
                    FanSequenceBridge.ReadString(frame, "file") != filename || size <= 0 ||
                    !IsMediaFile(Path.Combine(request.Session.Directory, filename), size))
                    throw new InvalidDataException($"分摊塔原始帧缺失或大小不符。{filename}");
            }
        }
        return new(request.Report, status, frames.GetArrayLength(), Convert.ToHexString(SHA256.HashData(bytes)))
        {
            ManualStop = request.ManualStop,
            StopReason = FanSequenceBridge.ReadString(report, "stopReason"),
        };
    }

    internal static string? ToolPath(FileInfo assembly)
    {
        var exe = new FileInfo(Path.Combine(FanSequenceExporter.ToolsDirectory(assembly), "VfxTowerExport.exe"));
        if (!exe.Exists) return null;
        if (!FanSequenceExporter.HasCapability(exe.FullName, "tower-export-capabilities.json", "tower-paced-operation-export-v1"))
            throw new InvalidOperationException($"分摊塔整理工具的版本或文件校验不符。{exe.FullName}");
        return exe.FullName;
    }

    internal static string OutputPath(TowerRecording recording) => Path.ChangeExtension(recording.Report, null) + "-Tower-AE";

    internal static async Task<string> ExportAsync(string? exe, TowerRecording recording, CancellationToken cancellation,
        Action<bool>? importerAvailable = null)
    {
        if (!recording.CanExport || !string.Equals(recording.IndexSha256,
            Convert.ToHexString(SHA256.HashData(FanSequenceBridge.ReadFile(recording.Report, IndexLimit))),
            StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("分摊塔原始索引无法整理或已发生变化。");

        string output = OutputPath(recording);
        if (!Directory.Exists(output))
        {
            if (exe == null) throw new FileNotFoundException("插件目录缺少分摊塔 AE 整理工具。");
            var start = new ProcessStartInfo(exe)
            {
                WorkingDirectory = Path.GetDirectoryName(exe)!,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8,
            };
            start.ArgumentList.Add(recording.Report);
            start.ArgumentList.Add(output);
            await FanSequenceExporter.RunToolAsync(start, "分摊塔 AE 整理", cancellation).ConfigureAwait(false);
        }
        var directory = new DirectoryInfo(output);
        if (!directory.Exists || (directory.Attributes & FileAttributes.ReparsePoint) != 0)
            throw new InvalidDataException($"找不到本次分摊塔整理目录。{output}");
        using var document = JsonDocument.Parse(FanSequenceBridge.ReadFile(Path.Combine(output, "sequence.json"), 16 * 1024 * 1024));
        var manifest = document.RootElement;
        if (FanSequenceBridge.ReadString(manifest, "schema") != "tower-paced-operation-export-v1" ||
            FanSequenceBridge.ReadString(manifest, "nativeIndex") != Path.GetFileName(recording.Report) ||
            !string.Equals(FanSequenceBridge.ReadString(manifest, "nativeIndexSha256"), recording.IndexSha256,
                StringComparison.OrdinalIgnoreCase) ||
            FanSequenceBridge.ReadInt(manifest, "recordedFrames") != recording.FrameCount)
            throw new InvalidDataException($"分摊塔整理目录与本次原始索引不符。{output}");
        for (int i = 1; i <= recording.FrameCount; i++)
        {
            string imageNumber = i.ToString("D6", CultureInfo.InvariantCulture);
            if (!IsMediaFile(Path.Combine(output, "01-multiply", $"multiply_{imageNumber}.exr")) ||
                !IsMediaFile(Path.Combine(output, "02-add", $"add_{imageNumber}.exr")) ||
                !IsMediaFile(Path.Combine(output, "coverage", $"coverage_{imageNumber}.png")))
                throw new InvalidDataException($"分摊塔整理目录缺少第 {i} 帧的素材。{output}");
        }
        bool declaresImporter = manifest.TryGetProperty("importer", out _);
        if (declaresImporter && (FanSequenceBridge.ReadString(manifest, "importer") != Importer ||
            !IsMediaFile(Path.Combine(output, Importer))))
            throw new InvalidDataException("分摊塔素材缺少清单中指定的 AE 导入脚本。");
        importerAvailable?.Invoke(declaresImporter);
        return output;
    }

    private static bool IsMediaFile(string path, int? expectedLength = null)
    {
        var file = new FileInfo(path);
        return file.Exists && (file.Attributes & FileAttributes.ReparsePoint) == 0 &&
            file.Length > 0 && (expectedLength == null || file.Length == expectedLength);
    }
}
