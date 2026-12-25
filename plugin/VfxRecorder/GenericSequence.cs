using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using RoundTableStudio;
using static RoundTableStudio.FanSequenceBridge;

namespace VfxRecorder;

// Generic affine recording (0.5.0+): select the draws that a same-session
// preset comparison found, replay them natively onto black/white/gray plates
// for every paced 60 fps frame, and export multiply/add EXR sequences.
// 0.7: also (or only) as H.264 / ProRes 4444 dual videos, and re-export from raw data.
internal static class GenericSequence
{
    internal const int MaxKeys = 128, DefaultFrames = 240, MaxFrames = 360;
    internal const string Importer = "导入通用特效序列.jsx", LoopImporter = "导入循环特效.jsx";
    private const int IndexLimit = 8 * 1024 * 1024;

    // One session-scoped generic key seen in playing samples and in none of the
    // empty samples. 0.6.1: default selection is every blended full-RGB draw,
    // including ones seen in a single sample (brief parts such as a splash);
    // non-blended or partial-mask draws are usually the effect light relighting
    // the scene and stay unchecked. R3b: Light is a lamp of the effect itself. It is added to the game's
    // light buffers, two targets at once, not to the picture; the capture extension ends a take on it.
    internal sealed record KeyInfo(string Key, string Label, int Shots, bool Blended, int WriteMask, bool Default, bool Light = false);
    internal sealed record Plan(string ComparisonPath, string ComparisonSha256, KeyInfo[] Keys)
    {
        internal string[] Defaults() => Keys.Where(k => k.Default).Select(k => k.Key).Take(MaxKeys).ToArray();
        // 0.7.1: every candidate is listed (0.7.0 kept the first 32 and showed that as the total).
        internal int DefaultCount => Keys.Count(k => k.Default);
        internal string CountText => $"候选共 {Keys.Length} 组，其中完整混合 {DefaultCount} 组";
        internal string? LightNotice => Keys.Count(k => k.Light) is > 0 and var lights
            ? $"这个特效自带照亮周围的灯光（{lights} 组）。灯光录不进素材，录到的是特效本身，没有它照在地面上的光。" : null;
        internal string? DefaultOverflowNotice => DefaultCount <= MaxKeys ? null :
            $"完整混合的候选有 {DefaultCount} 组，超过每次 {MaxKeys} 组的上限，只预选了排在前面的 {MaxKeys} 组；" +
            $"另外 {DefaultCount - MaxKeys} 组在列表中未勾选，这样录出来的素材会缺东西。可先取消不需要的组，再勾选需要的组。";
    }
    internal sealed record Take(FanSequenceRequest Request, string Index, string IndexSha256, int Frames,
        string[] Keys, int[] AffineMismatchFrames, string? StopReason)
    {
        internal RecordingLabel? Label { get; init; }
        internal int DrawnFrames { get; init; }   // with at least one of the chosen draws
    }

    private static void Require(bool ok, string reason) { if (!ok) throw new InvalidDataException(reason); }
    private static string Hash(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));
    internal static bool IsKey(string? key) => key is { Length: 16 } && key.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');

    // How many draws the installed capture extension takes at once: 16 before M2g.
    internal static int KeyLimit(JsonElement ready) => ReadInt(ready, "genericOperationMaxKeys");

    internal static bool Supported(JsonElement ready) => ReadFlag(ready, "genericOperationSupported") &&
        KeyLimit(ready) >= 1 && ReadInt(ready, "genericOperationMaxFrames") >= MaxFrames;

    // Session-scoped keys exist only in identity reports written by this game
    // process. Particle emitters change their element count every frame, so
    // candidates are generic keys present in changed playing samples and absent
    // from every empty sample, not draw states.
    // Nothing the effect draws is in any playing sample, or in any frame of a take. Some effects of the arenas come up only now and
    // then; why is not known. A batch plays them again (R3g).
    internal sealed class NotShownException(string reason) : InvalidOperationException(reason);

    // The float pictures the capture extension records (replay_generic): effects are drawn into those.
    // The game's own windows go straight into the finished 8-bit picture and are no effect (R3g).
    private static bool Recordable(JsonElement row)
    {
        if (Targets(row) != 1) return true;   // lights are listed and explained; older reports do not tell
        var target = row.GetProperty("identity").GetProperty("renderTargets")[0];
        return !target.TryGetProperty("viewFormat", out var format) || !format.TryGetInt32(out int value) || value is 2 or 10 or 26;
    }

    internal static Plan Collect(string comparisonPath, FanProbeSession session)
    {
        byte[] bytes = ReadFile(comparisonPath, 32 * 1024 * 1024);
        using var document = JsonDocument.Parse(bytes);
        var root = document.RootElement;
        Require(ReadString(root, "session") == session.Stem,
            "这份验证报告来自另一次游戏启动。绘制标识只在同一次启动内有效，请在本次游戏启动后重新验证。");
        bool hasEmpty = root.TryGetProperty("empty", out var empty), hasPlaying = root.TryGetProperty("playing", out var playing);
        Require(hasEmpty && hasPlaying && empty.ValueKind == JsonValueKind.Array && playing.ValueKind == JsonValueKind.Array,
            "验证报告缺少空场或播放样本。");
        int[] emptyShots = empty.EnumerateArray().Select(s => ReadInt(s, "shotNumber")).ToArray();
        // 0.6.1: every playing sample counts, not only those whose centre region
        // visibly changed -- large effects can reach beyond the centre crop.
        int[] changedShots = playing.EnumerateArray().Select(s => ReadInt(s, "shotNumber")).Where(n => n > 0).ToArray();
        Require(emptyShots.Length > 0 && changedShots.Length > 0, "验证报告没有可比较的空场或播放样本。");
        var emptyKeys = new HashSet<string>();
        foreach (int shot in emptyShots)
            foreach (var row in Rows(session, shot)) if (ReadString(row, "genericDrawKey") is { } key) emptyKeys.Add(key);
        var seen = new Dictionary<string, (int Shots, JsonElement First, SortedSet<int> Counts)>();
        foreach (int shot in changedShots)
        {
            var inShot = new HashSet<string>();
            foreach (var row in Rows(session, shot))
            {
                string? key = ReadString(row, "genericDrawKey");
                if (!IsKey(key) || emptyKeys.Contains(key!) || !Recordable(row)) continue;
                if (!seen.TryGetValue(key!, out var entry)) entry = (0, row.Clone(), new SortedSet<int>());
                entry.Counts.Add(ReadInt(row, "elementCount"));
                if (inShot.Add(key!)) entry.Shots++;
                seen[key!] = entry;
            }
        }
        var keys = seen.Select(pair =>
        {
            var row = pair.Value.First;
            bool blended = ReadFlag(row, "blendEnabled");
            int mask = ReadInt(row, "writeMask");
            string counts = string.Join('/', pair.Value.Counts.Take(5)) + (pair.Value.Counts.Count > 5 ? "…" : "");
            bool light = Targets(row) > 1;
            string label = FormattableString.Invariant(
                $"{pair.Key[..8]} · {counts} 索引 · {(blended ? "混合" : "不混合")} · 掩码 {mask} · {pair.Value.Shots}/{changedShots.Length} 张播放样本") +
                (pair.Value.Shots == 1 ? "（仅 1 张：可能是短暂部分，也可能是无关特效）" : "") + (light ? "（特效的灯光，不能录）" : "");
            return new KeyInfo(pair.Key, label, pair.Value.Shots, blended, mask, blended && mask == 15 && !light, light);
        }).OrderByDescending(k => k.Default).ThenByDescending(k => k.Blended).ThenByDescending(k => k.Shots)
          .ThenBy(k => k.Key, StringComparer.Ordinal).ToArray();
        Require(keys.Length > 0 || emptyKeys.Count > 0, "播放样本中没有空场未出现的通用录制标识。请确认已安装 0.5.0 以上的原生扩展，并重新验证。");
        if (keys.Length == 0)
            throw new NotShownException("播放时画面里没有多出任何东西，特效没有显示出来。可能是镜头离得太远、特效不在画面里，或它在这里放不出来。请先手动播放，确认看得见再验证。");
        return new(comparisonPath, Hash(bytes), keys);
    }

    // How many pictures a draw writes to; 0 in reports without this record.
    private static int Targets(JsonElement row) => row.TryGetProperty("identity", out var identity) && identity.ValueKind == JsonValueKind.Object &&
        identity.TryGetProperty("renderTargets", out var targets) && targets.ValueKind == JsonValueKind.Array ? targets.GetArrayLength() : 0;

    private static List<JsonElement> Rows(FanProbeSession session, int shot)
    {
        string name = session.Stem + (shot == 1 ? "" : FormattableString.Invariant($"-shot-{shot}")) + ".json";
        string path = Path.Combine(session.Directory, name);
        if (shot <= 0 || !File.Exists(path)) return [];
        using var report = JsonDocument.Parse(ReadFile(path, 32 * 1024 * 1024));
        if (!MatchesSession(report.RootElement, session, shot) || !report.RootElement.TryGetProperty("events", out var events))
            return [];
        return events.EnumerateArray().Select(e => e.Clone()).ToList();
    }

    internal static async Task<Take> RecordAsync(FanProbeSession session, string[] keys, int frames,
        CancellationToken cancellation, Func<bool> stopRequested, Action started, Action writing, RecordingLabel? label = null)
    {
        Require(keys.Length is >= 1 and <= MaxKeys && keys.Distinct().Count() == keys.Length && keys.All(IsKey), "所选绘制标识无效。");
        Require(frames is >= 2 and <= MaxFrames, "录制帧数超出范围。");
        var timer = Stopwatch.StartNew();
        (FanSequenceRequest Request, JsonElement Notice)? ready;
        while ((ready = ReadReady(session)) == null)
        {
            if (timer.Elapsed >= ReadyTimeout) throw new InvalidOperationException($"采集扩展尚无可用的新镜头。{session.Directory}");
            await Task.Delay(PollDelay, cancellation).ConfigureAwait(false);
        }
        Require(Supported(ready.Value.Notice), "当前采集扩展不支持通用试录。请安装 0.5.0 以上的原生扩展并重启游戏。");
        // Never record fewer than asked: the material would look finished with parts missing.
        Require(keys.Length <= KeyLimit(ready.Value.Notice), $"已选 {keys.Length} 组绘制，但装着的采集扩展一次最多录 {KeyLimit(ready.Value.Notice)} 组。请关闭游戏，换上与录制器同一版的采集扩展。");
        var request = ready.Value.Request with { ManualStop = true, RequestedFrames = frames, Paced60 = true,
            Reference = WantsReference(ready.Value.Notice, true), Stage = WantsStage(ready.Value.Notice, true),
            Continuous = WantsContinuous(ready.Value.Notice, true) };
        string command = request.Token + FormattableString.Invariant($":generic-manual60:{frames}:") + string.Join(',', keys) +
            request.ReferenceSuffix;
        bool requested = false;
        try
        {
            label?.Write(request.Report, request.Token);
            WriteArmFile(request, command, false);
            requested = true;
            started();
            await AwaitReportFileAsync(request, CaptureTimeout, cancellation, null, null, stopRequested, writing).ConfigureAwait(false);
        }
        catch
        {
            // Once requested, the index may still arrive after this plugin stopped waiting: its label stays (S9b).
            if (label != null && !requested && !File.Exists(request.Report)) TryDelete(request.Report + RecordingLabel.Suffix);
            throw;
        }
        return ReadCompleted(request, keys, frames) with { Label = label };
    }

    internal static Take ReadCompleted(FanSequenceRequest request, string[] keys, int frames)
    {
        byte[] bytes = ReadFile(request.Report, IndexLimit);
        using var document = JsonDocument.Parse(bytes);
        var report = document.RootElement;
        string? status = ReadString(report, "status");
        Require(ReadString(report, "schema") == "generic-native-operation-sequence-v1" &&
            MatchesSession(report, request.Session, request.Shot) && ReadString(report, "requestToken") == request.Token,
            "通用录制记录与本次请求不符。");
        Require(status != "operation_writer_byte_capacity_exhausted", MemoryFull(ReadInt(report, "observedFrames"), frames));
        Require(status == "complete", $"原生通用录制未完成（{status}）。");
        var recorded = report.GetProperty("genericKeys").EnumerateArray().Select(k => k.GetString()).ToArray();
        Require(recorded.SequenceEqual(keys) && ReadInt(report, "requestedFrames") == frames &&
            ReadString(report, "samplingMode") == PacedSamplingMode && ReadString(report, "captureExtent") == "full_target",
            "通用录制记录的标识、帧数或采样方式不符。");
        var rows = report.GetProperty("frames");
        var mismatch = rows.EnumerateArray().Where(f => ReadFlag(f, "affineMismatch")).Select(f => ReadInt(f, "index")).ToArray();
        return new(request, request.Report, Hash(bytes), rows.GetArrayLength(), keys, mismatch, ReadString(report, "stopReason"))
            { DrawnFrames = rows.EnumerateArray().Count(f => ReadInt(f, "genericDraws") > 0) };
    }

    // An effect that was there for the samples can still stay away when it is played for the take: every
    // draw of the scene is there, only its own are missing (R3h). There is nothing to export then.
    internal static void RequireShown(Take take)
    {
        if (take.DrawnFrames == 0) throw new NotShownException($"录到的 {take.Frames} 帧里都没有这个特效，这一次播放没有显示出来，没有生成素材。镜头和预设不用改，再录一次即可。");
    }

    // The extension holds a take in memory, up to a fixed size. A little less than what fitted fits again.
    internal static string MemoryFull(int recorded, int frames) =>
        FormattableString.Invariant($"特效占的画面太大，录到第 {recorded} 帧（要录 {frames} 帧）时采集扩展的内存用满了，这次没有存下来。") +
        (recorded >= 80 ? FormattableString.Invariant($"请把最长秒数调到 {Math.Floor(recorded * 0.95 / 6) / 10:0.0} 秒以内，或把镜头拉远一些再录。") : "请把镜头拉远一些再录。");

    // 0.6 export options. Half precision and cropping shrink the EXR layers;
    // AfterExport decides what happens to the raw frames once export succeeded.
    internal enum AfterExport { Keep, Pack, Delete }
    // 0.7: formats are chosen independently ("exr", "h264", "prores"); H.264 dual video is the default.
    internal static readonly string[] AllFormats = ["exr", "h264", "prores"];
    internal static string FormatName(string format) => format switch
    {
        "exr" => "EXR 序列", "h264" => "H.264 双视频", "prores" => "ProRes 4444 双视频", _ => format,
    };
    internal sealed record ExportOptions(bool Half = true, bool Crop = false, bool Coverage = false, AfterExport Raw = AfterExport.Pack,
        string[]? Formats = null, string? Ffmpeg = null, bool Preview = false)
    {
        internal string[] Chosen => Formats is { Length: > 0 } f ? AllFormats.Where(x => Array.IndexOf(f, x) >= 0).ToArray() : ["h264"];
    }
    internal sealed record ExportResult(string Folder, long ImageBytes, double Seconds, string RawNote, string[] Formats, string? VideoNote,
        string? Preview = null, string? PreviewNote = null, string? Shot = null);
    internal sealed record Progress(string Phase, int Done, int Total);

    internal static string ProgressPath(Take take) => take.Index + ".progress.json";

    internal static Progress? ReadProgress(string path)
    {
        try
        {
            // 0.6.1: share read/write/delete so the exporter can atomically
            // replace the file while the panel is reading it.
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);
            if (stream.Length is <= 0 or > 4096) return null;
            var bytes = new byte[(int)stream.Length];
            stream.ReadExactly(bytes);
            using var doc = JsonDocument.Parse(bytes);
            var root = doc.RootElement;
            return new(ReadString(root, "phase") ?? "", ReadInt(root, "done"), ReadInt(root, "total"));
        }
        catch (Exception e) when (e is IOException or JsonException or InvalidDataException or UnauthorizedAccessException
            or InvalidOperationException or KeyNotFoundException or FormatException)
        { return null; }
    }

    internal static string Megabytes(long bytes) => bytes >= 1L << 30
        ? FormattableString.Invariant($"{bytes / (double)(1L << 30):0.00} GB")
        : FormattableString.Invariant($"{bytes / (double)(1L << 20):0} MB");

    internal static IEnumerable<string> ExportArguments(Take take, string output, ExportOptions options)
    {
        yield return "--index"; yield return take.Index;
        yield return "--out"; yield return output;
        yield return "--paced-operations";
        yield return "--exr-precision"; yield return options.Half ? "half" : "full";
        yield return options.Crop ? "--crop" : "--no-crop";
        if (options.Coverage) yield return "--coverage";
        yield return "--formats"; yield return string.Join(',', options.Chosen);
        if (!string.IsNullOrWhiteSpace(options.Ffmpeg)) { yield return "--ffmpeg"; yield return options.Ffmpeg.Trim(); }
        if (options.Preview) yield return "--preview";
        yield return "--after-export";
        yield return options.Raw switch { AfterExport.Pack => "pack", AfterExport.Delete => "delete", _ => "keep" };
        yield return "--progress"; yield return ProgressPath(take);
    }

    // S9: named takes go to <library>/<group>/<name>; without a label the folder lies next to the index as before.
    internal static string OutputPath(Take take) => take.Label?.ExportFolder ??
        Path.Combine(take.Request.Session.Directory, Path.GetFileNameWithoutExtension(take.Index) + "-generic-AE");

    internal static async Task<ExportResult> ExportAsync(FileInfo? assembly, Take take, ExportOptions options, CancellationToken cancellation)
    {
        string exe = FanSequenceExporter.ToolPath(assembly);
        Require(File.Exists(exe), "找不到导出工具。请把插件包里的 Tools 文件夹和插件一起完整解压。");
        string output = OutputPath(take);
        Require(!Directory.Exists(output), "该录制已导出过。");
        var start = new ProcessStartInfo(exe) { WorkingDirectory = Path.GetDirectoryName(exe)!, UseShellExecute = false,
            CreateNoWindow = true, RedirectStandardError = true, RedirectStandardOutput = true,
            StandardErrorEncoding = Encoding.UTF8, StandardOutputEncoding = Encoding.UTF8 };
        foreach (string arg in ExportArguments(take, output, options)) start.ArgumentList.Add(arg);
        var timer = Stopwatch.StartNew();
        try
        {
            var run = await FanSequenceExporter.RunToolForResultAsync(start, "通用序列导出", cancellation).ConfigureAwait(false);
            if (run.ExitCode != 0)
                throw new InvalidDataException("通用序列未导出。" + (string.IsNullOrWhiteSpace(run.Error) ? run.Output : run.Error).Trim());
        }
        finally { TryDelete(ProgressPath(take)); TryDelete(ProgressPath(take) + ".tmp"); }
        return ReadExport(output, take, timer.Elapsed.TotalSeconds);
    }

    internal static ExportResult ReadExport(string output, Take take, double seconds)
    {
        using var manifest = JsonDocument.Parse(ReadFile(Path.Combine(output, "sequence.json"), 16 * 1024 * 1024));
        var m = manifest.RootElement;
        Require(ReadString(m, "schema") == "generic-paced-operation-export-v1" && ReadString(m, "nativeIndexSha256") == take.IndexSha256 &&
            ReadString(m, "importer") == Importer && File.Exists(Path.Combine(output, Importer)),
            "导出目录与本次录制不符。");
        long images = m.TryGetProperty("performance", out var perf) && perf.TryGetProperty("imageBytes", out var b) &&
            b.TryGetInt64(out long value) ? value : 0;
        return new(output, images, seconds, RawNote(m), Formats(m), ReadString(m, "videoSkipped"),
            PreviewFile(m, output), ReadString(m, "previewSkipped"),
            m.TryGetProperty("shot", out var shot) ? ReadString(shot, "summary") : ReadString(m, "shotSkipped"));
    }

    // Nobody watches a batch (R3b). The export looks at the edge of every frame; how large the effect is
    // comes from the preview, the brightest frame cut to what is drawn in it.
    internal static string? FramingNote(string folder, string? preview)
    {
        try
        {
            using var manifest = JsonDocument.Parse(ReadFile(Path.Combine(folder, "sequence.json"), IndexLimit));
            if (manifest.RootElement.TryGetProperty("edge", out var edge) && ReadInt(edge, "visibleFrames") is > 0 and var cut)
                return $"特效有 {cut} 帧碰到了画面边缘，超出的部分被切掉了，请把镜头拉远再录";
            if (preview == null) return null;
            Span<byte> head = stackalloc byte[24];
            using (var file = File.OpenRead(preview)) file.ReadExactly(head);
            Require(head[..8].SequenceEqual((ReadOnlySpan<byte>)[137, 80, 78, 71, 13, 10, 26, 10]), "不是 PNG。");
            int width = System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(head[16..]), height = System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(head[20..]);
            int fullHeight = ReadInt(manifest.RootElement, "height");
            return Math.Max(width, height) < fullHeight / 6 ? $"特效在画面里很小（最亮时约 {width}×{height} 像素），放大会糊，可以把镜头拉近再录" : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or InvalidDataException) { return null; }
    }

    internal const string PreviewName = "预览.png";
    internal static string? PreviewFile(JsonElement manifest, string folder)
    {
        if (!manifest.TryGetProperty("preview", out var preview) || preview.ValueKind != JsonValueKind.Object ||
            ReadString(preview, "file") is not { } name || name != Path.GetFileName(name) ||
            !name.EndsWith(PreviewName, StringComparison.Ordinal)) return null;
        string file = Path.Combine(folder, name);
        return File.Exists(file) ? file : null;
    }

    internal static string[] Formats(JsonElement manifest) =>
        manifest.TryGetProperty("formats", out var list) && list.ValueKind == JsonValueKind.Array
            ? list.EnumerateArray().Select(f => f.GetString() ?? "").Where(x => Array.IndexOf(AllFormats, x) >= 0).ToArray()
            : ["exr"];

    private static ProcessStartInfo Tool(FileInfo? assembly, IEnumerable<string> args)
    {
        string exe = FanSequenceExporter.ToolPath(assembly);
        Require(File.Exists(exe), "找不到导出工具。请把插件包里的 Tools 文件夹和插件一起完整解压。");
        var start = new ProcessStartInfo(exe) { WorkingDirectory = Path.GetDirectoryName(exe)!, UseShellExecute = false,
            CreateNoWindow = true, RedirectStandardError = true, RedirectStandardOutput = true,
            StandardErrorEncoding = Encoding.UTF8, StandardOutputEncoding = Encoding.UTF8 };
        foreach (string arg in args) start.ArgumentList.Add(arg);
        return start;
    }

    private static string LastLine(string output) =>
        output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).LastOrDefault() ?? "";

    // 0.7: which ffmpeg the exporter would use.
    internal sealed record FfmpegInfo(string? Path, string? Version, string? Error);

    internal static async Task<FfmpegInfo> FindFfmpegAsync(FileInfo? assembly, string? path, CancellationToken cancellation)
    {
        var args = new List<string> { "--find-ffmpeg" };
        if (!string.IsNullOrWhiteSpace(path)) { args.Add("--ffmpeg"); args.Add(path.Trim()); }
        var run = await FanSequenceExporter.RunToolForResultAsync(Tool(assembly, args), "查找 ffmpeg", cancellation).ConfigureAwait(false);
        if (run.ExitCode != 0) return new(null, null, (string.IsNullOrWhiteSpace(run.Error) ? run.Output : run.Error).Trim());
        using var doc = JsonDocument.Parse(LastLine(run.Output));
        var r = doc.RootElement;
        return new(ReadString(r, "path"), ReadString(r, "version"), ReadString(r, "error"));
    }

    // 0.7: export more formats from the raw data of earlier recordings.
    // 0.7.1: per-format integrity -- "found" (light check), "verified" (full
    // check), "damaged" (needs exporting again) or "missing" -- and the backup
    // left by a re-export whose rollback did not finish.
    internal sealed record FormatState(string State, string Detail);
    // 0.7.1 review (R2): an entry can come from a re-export journal alone, when
    // the export folder or its sequence.json is gone or unreadable ("Manifest").
    // Such an entry, and any entry with a pending backup, cannot be exported again.
    internal sealed record ExportEntry(string Folder, string Name, string Index, int Frames, string[] Formats, string Raw,
        IReadOnlyDictionary<string, FormatState>? States = null, string? Interrupted = null,
        string Manifest = "ok", int BackupCount = 0, string? Next = null)
    {
        // S10, for the library page: null outside the library, "" directly in it.
        internal string? Group { get; init; }
        internal string? Preview { get; init; }
        internal double? Seconds { get; init; }
        internal string? PresetName { get; init; }
        internal string? Token { get; init; }  // which recording it is
        internal string? Shot { get; init; }   // M1: how it was shot, in metres
        internal long Modified { get; init; }
        internal string? Effect { get; init; }        // the preset's path
        internal DateTimeOffset? RecordedAt { get; init; }
        internal long Bytes { get; init; }            // what deleting it moves away, raw data included
        internal DateTimeOffset Taken => RecordedAt ?? DateTimeOffset.FromUnixTimeSeconds(Modified);
        internal bool Removable => Interrupted == null && ManifestReadable;
        internal bool ManifestReadable => Manifest == "ok";
        internal bool CanExport => Raw is "raw" or "packed" && Interrupted == null && ManifestReadable;
        internal string FramesText => Frames > 0 ? $"{Frames} 帧" : "帧数未知";
        internal string? ManifestText => Manifest switch
        {
            "ok" => null, "missing" => "导出清单 sequence.json 不存在", "unreadable" => "导出清单 sequence.json 无法读取",
            "folder-missing" => "导出目录不存在", _ => "导出清单状态未知",
        };
        internal string? PendingText => Interrupted == null ? null : Next ??
            $"上次补导出没有完成，原来的素材保存在：{Interrupted}" + (BackupCount > 1 ? $"（另有 {BackupCount - 1} 个较早的备份目录）" : "") +
            "。请先把备份中的文件放回导出目录，或确认不再需要，再删除备份目录；之后才能再次补导出。";
        internal FormatState? StateOf(string format) => States != null && States.TryGetValue(format, out var s) ? s : null;
        internal string[] Damaged => AllFormats.Where(f => StateOf(f)?.State == "damaged").ToArray();
        internal string HaveText => Formats.Length == 0 ? "无完整格式" : string.Join("、", Formats.Select(f =>
            FormatName(f) + (StateOf(f)?.State == "verified" ? "（已核验）" : "（已发现文件）")));
        internal string? DamagedText => Damaged.Length == 0 ? null :
            "需要重新导出：" + string.Join("；", Damaged.Select(f => $"{FormatName(f)}（{StateOf(f)!.Detail}）"));
        internal string VerifiedText => DamagedText ??
            (Formats.Length > 0 ? "所列格式完整。" : "没有找到图层文件。" + (CanExport ? "可以用「补导出」重新生成。" : ""));
        internal string RawText => Raw switch
        {
            "raw" => "原始数据未压缩", "packed" => "原始数据已压缩", "deleted" => "原始数据已删除，无法重新导出",
            "missing" => "找不到原始记录", "unknown" => "原始数据状态未知", _ => "原始数据不完整",
        };
    }

    internal static async Task<ExportEntry[]> ScanExportsAsync(FileInfo? assembly, string folder, CancellationToken cancellation, string? library = null)
    {
        // The list can exceed the tool's bounded stdout, so it comes back in a file.
        string list = Path.Combine(Path.GetTempPath(), $"vfxrecorder-scan-{Guid.NewGuid():N}.json");
        byte[] bytes;
        try
        {
            var run = await FanSequenceExporter.RunToolForResultAsync(Tool(assembly, ["--scan-exports", folder, "--json-out", list, .. LibraryArguments(library)]),
                "扫描导出", cancellation).ConfigureAwait(false);
            if (run.ExitCode != 0)
                throw new InvalidDataException("无法扫描导出目录。" + (string.IsNullOrWhiteSpace(run.Error) ? run.Output : run.Error).Trim());
            bytes = ReadFile(list, 8 * 1024 * 1024);
        }
        finally { TryDelete(list); }
        return ParseExports(bytes);
    }

    private static string[] LibraryArguments(string? library) => string.IsNullOrWhiteSpace(library) ? [] : ["--library", library];

    // The same effect recorded more than once in one group, the newest take of each first.
    internal static ExportEntry[][] Repeats(IEnumerable<ExportEntry> entries) => entries
        .Where(e => e is { Removable: true, Group: not null, Effect.Length: > 0 })
        .GroupBy(e => (Group: e.Group!.ToUpperInvariant(), Effect: e.Effect!))
        .Where(g => g.Count() > 1).Select(g => g.OrderByDescending(e => e.Taken).ThenByDescending(e => e.Name, StringComparer.Ordinal).ToArray())
        .OrderBy(g => g[0].Group, StringComparer.CurrentCulture).ThenBy(g => g[0].Name, StringComparer.CurrentCulture).ToArray();

    // Deletes whole takes, raw data included, into the recycle bin. The tool checks each against a scan of its own.
    internal static async Task<string> RemoveExportsAsync(FileInfo? assembly, string folder, string? library, IReadOnlyList<ExportEntry> takes, CancellationToken cancellation)
    {
        Require(takes.Count > 0, "没有选择要删除的素材。");
        string list = Path.Combine(Path.GetTempPath(), $"vfxrecorder-remove-{Guid.NewGuid():N}.json");
        try
        {
            await File.WriteAllTextAsync(list, RemovalList(takes), new UTF8Encoding(false), cancellation).ConfigureAwait(false);
            return RemovalText(LastLine(await RunFolderToolAsync(assembly, "删除素材", TimeSpan.FromHours(1), cancellation,
                ["--remove-exports", folder, "--list", list, "--progress", CompactProgressPath(folder), .. LibraryArguments(library)]).ConfigureAwait(false), ""));
        }
        finally { TryDelete(list); TryDelete(CompactProgressPath(folder)); TryDelete(CompactProgressPath(folder) + ".tmp"); }
    }

    internal static string RemovalList(IEnumerable<ExportEntry> takes) => JsonSerializer.Serialize(takes.Select(e => new { folder = e.Folder, token = e.Token }));

    internal static string RemovalText(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var r = doc.RootElement;
        Require(ReadString(r, "schema") == "vfx-recorder-removal-v1", "整理工具和插件版本不一致，请把插件文件夹完整换成同一个包。");
        int removed = ReadInt(r, "removed"), failed = ReadInt(r, "failed");
        string text = removed > 0 ? $"已把 {removed} 次录制移到回收站（{Megabytes(Long(r, "bytes"))}）。清空回收站后才会腾出空间。" : "";
        if (failed == 0) return text;
        var errors = r.GetProperty("errors").EnumerateArray().Select(e => e.GetString()).ToArray();
        return text + $"有 {failed} 次没有删除：" + string.Join("；", errors) + (failed > errors.Length ? " 等" : "") + "。";
    }

    internal static ExportEntry[] ParseExports(byte[] bytes)
    {
        using var doc = JsonDocument.Parse(bytes);
        return doc.RootElement.GetProperty("exports").EnumerateArray().Select(e => new ExportEntry(
            ReadString(e, "folder") ?? "", ReadString(e, "name") ?? "", ReadString(e, "index") ?? "", ReadInt(e, "frames"),
            e.GetProperty("formats").EnumerateArray().Select(f => f.GetString() ?? "").Where(x => Array.IndexOf(AllFormats, x) >= 0).ToArray(),
            ReadString(e, "raw") ?? "", ReadStates(e), ReadString(e, "interrupted"),
            ReadString(e, "manifest") ?? "ok", BackupCount(e), ReadString(e, "next"))
        {
            Group = e.TryGetProperty("group", out var g) && g.ValueKind == JsonValueKind.String ? g.GetString() : null,
            Preview = ReadString(e, "preview"),
            Seconds = e.TryGetProperty("seconds", out var s) && s.ValueKind == JsonValueKind.Number ? s.GetDouble() : null,
            PresetName = ReadString(e, "presetName"),
            Shot = ReadString(e, "shot"),
            Token = ReadString(e, "token"),
            Modified = e.TryGetProperty("modified", out var m) && m.ValueKind == JsonValueKind.Number ? m.GetInt64() : 0,
            Effect = ReadString(e, "effect"),
            RecordedAt = DateTimeOffset.TryParse(ReadString(e, "recordedAt"), System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.AssumeLocal, out var taken) ? taken : null,
            Bytes = Long(e, "bytes"),
        }).ToArray();
    }

    private static int BackupCount(JsonElement e) =>
        e.TryGetProperty("interruptedBackups", out var list) && list.ValueKind == JsonValueKind.Array ? list.GetArrayLength() :
        ReadString(e, "interrupted") != null ? 1 : 0;

    private static Dictionary<string, FormatState>? ReadStates(JsonElement e)
    {
        if (!e.TryGetProperty("formatStates", out var states) || states.ValueKind != JsonValueKind.Object) return null;
        return states.EnumerateObject().Where(p => Array.IndexOf(AllFormats, p.Name) >= 0 && p.Value.ValueKind == JsonValueKind.Object)
            .ToDictionary(p => p.Name, p => new FormatState(ReadString(p.Value, "state") ?? "", ReadString(p.Value, "detail") ?? ""));
    }

    // 0.7.1: full integrity check of one export (SHA-256, or decoding for exports written before 0.7.1).
    internal static async Task<ExportEntry> VerifyExportAsync(FileInfo? assembly, ExportEntry entry, string? ffmpeg, CancellationToken cancellation)
    {
        Require(entry.ManifestReadable, (entry.ManifestText ?? "") + "，无法核验。");
        var args = new List<string> { "--verify-export", entry.Folder };
        if (!string.IsNullOrWhiteSpace(ffmpeg)) { args.Add("--ffmpeg"); args.Add(ffmpeg.Trim()); }
        var run = await FanSequenceExporter.RunToolForResultAsync(Tool(assembly, args), "核验导出", cancellation).ConfigureAwait(false);
        if (run.ExitCode != 0)
            throw new InvalidDataException("无法核验。" + (string.IsNullOrWhiteSpace(run.Error) ? run.Output : run.Error).Trim());
        using var doc = JsonDocument.Parse(LastLine(run.Output));
        var states = ReadStates(doc.RootElement) ?? throw new InvalidDataException("核验结果缺少格式状态。");
        string[] formats = AllFormats.Where(f => states.TryGetValue(f, out var st) && st.State is "found" or "verified").ToArray();
        return entry with { States = states, Formats = formats };
    }

    internal sealed class FormatsExistException(string message) : Exception(message);

    internal static string ReexportProgressPath(ExportEntry entry) => Path.Combine(entry.Folder, "reexport.progress.json");

    internal static IEnumerable<string> ReexportArguments(ExportEntry entry, string[] formats, bool half, string? ffmpeg, bool overwrite)
    {
        yield return "--index"; yield return entry.Index;
        yield return "--add-formats"; yield return entry.Folder;
        yield return "--formats"; yield return string.Join(',', AllFormats.Where(x => Array.IndexOf(formats, x) >= 0));
        yield return "--exr-precision"; yield return half ? "half" : "full";
        if (!string.IsNullOrWhiteSpace(ffmpeg)) { yield return "--ffmpeg"; yield return ffmpeg.Trim(); }
        if (overwrite) yield return "--overwrite";
        yield return "--progress"; yield return ReexportProgressPath(entry);
    }

    internal static async Task<string> ReexportAsync(FileInfo? assembly, ExportEntry entry, string[] formats, bool half,
        string? ffmpeg, bool overwrite, CancellationToken cancellation)
    {
        Require(entry.PendingText == null, entry.PendingText ?? "");
        Require(entry.ManifestReadable, (entry.ManifestText ?? "") + "。");
        Require(entry.CanExport, entry.RawText + "。");
        (int ExitCode, string Output, string Error) run;
        try
        {
            run = await FanSequenceExporter.RunToolForResultAsync(Tool(assembly, ReexportArguments(entry, formats, half, ffmpeg, overwrite)),
                "重新导出", cancellation).ConfigureAwait(false);
        }
        finally { TryDelete(ReexportProgressPath(entry)); TryDelete(ReexportProgressPath(entry) + ".tmp"); }
        string error = (string.IsNullOrWhiteSpace(run.Error) ? run.Output : run.Error).Trim();
        if (run.ExitCode == 3) throw new FormatsExistException(error);
        if (run.ExitCode != 0) throw new InvalidDataException(error);
        using var doc = JsonDocument.Parse(LastLine(run.Output));
        var r = doc.RootElement;
        var added = r.GetProperty("added").EnumerateArray().Select(f => FormatName(f.GetString() ?? "")).ToArray();
        return $"{entry.Name}：已导出 {string.Join("、", added)}。" + (ReadString(r, "note") ?? "");
    }

    // 0.8.0 (S7): one raw frame as a transparent PNG in the recording's export folder.
    internal sealed record StillResult(string File, int Frame, int Width, int Height, string Backing, double MeanError, double P99Error,
        bool SmallerThanAsked, bool Preview = false)
    {
        internal string Summary => (Preview ? "已换成新的预览图。" : "") + FormattableString.Invariant($"已导出第 {Frame} 帧：{Width} × {Height}。") +
            FormattableString.Invariant($"按原尺寸、在所选底色范围的中间灰上与原样比较：平均误差 {MeanError:0.0}，99% 的像素不超过 {P99Error:0}（满分 255）。") +
            (P99Error > 40 ? "这个特效发光较多，单张图只能近似；效果不满意时换一帧或换底色。" : "") +
            (SmallerThanAsked ? "录制时特效在画面里比所选尺寸小，没有放大；想要更大的图，请把镜头拉近重录。" : "");
    }

    internal static IEnumerable<string> StillArguments(string index, string folder, int frame, string backing, int longest,
        bool preview = false)
    {
        yield return "--index"; yield return index;
        yield return "--still"; yield return folder;
        yield return "--still-frame"; yield return frame.ToString(System.Globalization.CultureInfo.InvariantCulture);
        yield return "--still-backing"; yield return backing;
        if (preview) { yield return "--still-preview"; yield break; }   // always as recorded
        yield return "--still-size"; yield return longest.ToString(System.Globalization.CultureInfo.InvariantCulture);
    }

    internal static StillResult ReadStill(string output, string folder, int frame = -1, string? backing = null,
        bool preview = false)
    {
        using var doc = JsonDocument.Parse(LastLine(output));
        var r = doc.RootElement;
        double Number(string name) => r.TryGetProperty(name, out var v) && v.TryGetDouble(out double n) ? n : throw new InvalidDataException("静态图结果不完整。");
        string file = ReadString(r, "file") ?? "";
        string expected = preview ? Path.GetFullPath(folder) : Path.Combine(Path.GetFullPath(folder), "04-still");
        Require(string.Equals(Path.GetDirectoryName(file), expected, StringComparison.OrdinalIgnoreCase) && File.Exists(file) &&
            (!preview || file.EndsWith(PreviewName, StringComparison.Ordinal)), "静态图没有写到这次录制的导出目录。");
        // The answer must be for the request (S8, astra M08).
        var still = new StillResult(file, ReadInt(r, "frame"), ReadInt(r, "width"), ReadInt(r, "height"), ReadString(r, "backing") ?? "",
            Number("meanError"), Number("p99Error"), ReadFlag(r, "smallerThanAsked"), preview);
        Require(still.Width > 0 && still.Height > 0 && (frame < 0 || still.Frame == frame) && (backing == null || still.Backing == backing),
            "静态图结果与请求不符。");
        return still;
    }

    internal static async Task<StillResult> ExportStillAsync(FileInfo? assembly, string index, string folder, int frame, string backing,
        int longest, CancellationToken cancellation, bool preview = false)
    {
        var run = await FanSequenceExporter.RunToolForResultAsync(Tool(assembly, StillArguments(index, folder, frame, backing, longest, preview)),
            "导出静态图", cancellation).ConfigureAwait(false);
        if (run.ExitCode != 0) throw new InvalidDataException((string.IsNullOrWhiteSpace(run.Error) ? run.Output : run.Error).Trim());
        return ReadStill(run.Output, folder, frame, backing, preview);
    }

    // 0.9: a take that lasts, as a video that can go on for ever (tools/graphics/loop_export.py).
    internal sealed record LoopPoint(int Start, int End, double Seconds, int Fade, string Quality)
    {
        internal string Text => FormattableString.Invariant($"每 {Seconds:0.0#} 秒循环一次 · ") + Quality switch
        {
            "close" => "接头几乎看不出", "slight" => "接头差别很小", _ => "接头差别较大，先看预览",
        };
    }

    // The frames are small pictures on sheets, so that a loop can be watched before it is made.
    internal sealed record LoopAnswer(LoopPoint[] Loops, double Fps, int[] Timeline, string? Reason, string[] Sheets, int Columns, int Rows, int Width, int Height)
    {
        internal string Nothing => Reason == "ends"
            ? "这个特效会自己结束，不能循环。循环只适合一直播放的特效，比如地面范围、塔、场地机关。"
            : "没有找到能接上的位置。如果特效本来会一直播放，录长一些再试，最好录到它重复两三遍。";

        // What is on screen after so long: a frame, and near the joint the one it fades into (-1: none).
        internal (int Frame, int Into, float Share) At(LoopPoint loop, double seconds)
        {
            int length = loop.End - loop.Start, tick = loop.Start + (int)((long)(Math.Max(0, seconds) * Fps) % length), step = tick - (loop.End - loop.Fade) + 1;
            return step > 0 ? (Timeline[tick], Timeline[tick - length], step / (loop.Fade + 1f)) : (Timeline[tick], -1, 0);
        }

        internal int[] SheetsOf(LoopPoint loop) =>
            Timeline[(loop.Start - loop.Fade)..loop.End].Select(f => f / (Columns * Rows)).Distinct().Order().ToArray();
    }

    internal sealed record LoopResult(string Folder, double Seconds, double CompSeconds)
    {
        internal string Summary => $"循环做好了，在素材文件夹里的「{Path.GetFileName(Folder)}」。在 AE 里运行那里面的「{LoopImporter}」。";
    }

    private static string LoopProgress(string work) => Path.Combine(work, "progress.json");
    internal static Progress? ReadLoopProgress(string work) => ReadProgress(LoopProgress(work));

    // A loop is a video; whoever exports EXR only gets the small one.
    internal static string[] LoopFormats(string[] chosen) => chosen.Where(f => f != "exr").DefaultIfEmpty("h264").ToArray();

    internal static IEnumerable<string> FindLoopArguments(string index, string folder, string work) =>
        ["--index", index, "--find-loops", folder, "--loop-preview", work, "--progress", LoopProgress(work)];

    internal static IEnumerable<string> LoopArguments(string index, string folder, int start, int end, string[] formats, string? ffmpeg, string work)
    {
        yield return "--index"; yield return index;
        yield return "--loop"; yield return folder;
        yield return "--loop-start"; yield return start.ToString(CultureInfo.InvariantCulture);
        yield return "--loop-end"; yield return end.ToString(CultureInfo.InvariantCulture);
        yield return "--formats"; yield return string.Join(',', formats);
        if (!string.IsNullOrWhiteSpace(ffmpeg)) { yield return "--ffmpeg"; yield return ffmpeg.Trim(); }
        yield return "--progress"; yield return LoopProgress(work);
    }

    internal static LoopAnswer ReadLoops(string work)
    {
        using var doc = JsonDocument.Parse(FanSequenceBridge.ReadFile(Path.Combine(work, "loops.json"), 1024 * 1024));
        var r = doc.RootElement;
        try
        {
            double fps = r.GetProperty("fps").GetDouble();
            var timeline = r.GetProperty("timeline").EnumerateArray().Select(t => t.GetInt32()).ToArray();
            var loops = r.GetProperty("loops").EnumerateArray().Select(l => new LoopPoint(l.GetProperty("start").GetInt32(), l.GetProperty("end").GetInt32(),
                l.GetProperty("seconds").GetDouble(), l.GetProperty("fade").GetInt32(), l.GetProperty("quality").GetString() ?? "")).ToArray();
            if (loops.Length == 0) return new(loops, fps, timeline, ReadString(r, "reason"), [], 0, 0, 0, 0);
            var look = r.GetProperty("preview");
            var names = look.GetProperty("sheets").EnumerateArray().Select(s => s.GetString() ?? "").ToArray();
            var answer = new LoopAnswer(loops, fps, timeline, null, names.Select(n => Path.Combine(work, n)).ToArray(), ReadInt(look, "columns"), ReadInt(look, "rows"),
                ReadInt(look, "width"), ReadInt(look, "height"));
            Require(fps is > 0 and <= 240 && answer is { Columns: > 0 and <= 64, Rows: > 0 and <= 64, Width: > 0, Height: > 0 } &&
                names.All(n => n.Length > 0 && n == Path.GetFileName(n) && File.Exists(Path.Combine(work, n))) &&
                timeline.All(f => f >= 0 && f < names.Length * answer.Columns * answer.Rows) &&
                loops.All(l => l.Fade >= 0 && l.Start >= l.Fade && l.End - l.Start > l.Fade && l.End <= timeline.Length), "循环点的结果不完整。");
            return answer;
        }
        catch (Exception e) when (e is KeyNotFoundException or InvalidOperationException or FormatException) { throw new InvalidDataException("循环点的结果不完整。"); }
    }

    internal static LoopResult ReadLoop(string output, string folder, int start, int end)
    {
        using var doc = JsonDocument.Parse(LastLine(output));
        var r = doc.RootElement;
        string made = ReadString(r, "folder") ?? "";
        Require(made.Length > 0 && string.Equals(Path.GetDirectoryName(made), Path.GetFullPath(folder), StringComparison.OrdinalIgnoreCase) && Directory.Exists(made),
            "循环没有写到这次录制的导出目录。");
        double Number(string name) => r.TryGetProperty(name, out var v) && v.TryGetDouble(out double n) && n > 0 ? n : throw new InvalidDataException("循环的结果不完整。");
        Require(ReadInt(r, "start") == start && ReadInt(r, "end") == end, "循环的结果与请求不符。");
        return new(made, Number("seconds"), Number("compSeconds"));
    }

    internal static async Task<LoopAnswer> FindLoopsAsync(FileInfo? assembly, string index, string folder, string work, CancellationToken cancellation)
    {
        Directory.CreateDirectory(work);
        var run = await FanSequenceExporter.RunToolForResultAsync(Tool(assembly, FindLoopArguments(index, folder, work)), "查找循环点", cancellation).ConfigureAwait(false);
        if (run.ExitCode != 0) throw new InvalidDataException((string.IsNullOrWhiteSpace(run.Error) ? run.Output : run.Error).Trim());
        return ReadLoops(work);
    }

    internal static async Task<LoopResult> MakeLoopAsync(FileInfo? assembly, string index, string folder, LoopPoint loop, string[] formats, string? ffmpeg, string work,
        CancellationToken cancellation)
    {
        TryDelete(LoopProgress(work));
        var run = await FanSequenceExporter.RunToolForResultAsync(Tool(assembly, LoopArguments(index, folder, loop.Start, loop.End, formats, ffmpeg, work)), "做成循环",
            cancellation).ConfigureAwait(false);
        if (run.ExitCode != 0) throw new InvalidDataException((string.IsNullOrWhiteSpace(run.Error) ? run.Output : run.Error).Trim());
        return ReadLoop(run.Output, folder, loop.Start, loop.End);
    }

    private static long Long(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.TryGetInt64(out long n) ? n : 0;

    internal static string RawNote(JsonElement manifest)
    {
        if (!manifest.TryGetProperty("rawArchive", out var raw) || raw.ValueKind != JsonValueKind.Object)
            return "原始数据保持未压缩。";
        if (ReadString(raw, "error") is { } error)
            return (ReadString(raw, "action") == "delete" ? "原始数据没有按设置删除（" : "原始数据压缩未完成，原文件保持不变（") +
                (error.Length > 120 ? error[..119] + "…" : error) + "）。";
        if (raw.TryGetProperty("deleted", out var deleted) && deleted.ValueKind == JsonValueKind.True)
            return $"已按设置删除原始数据，释放 {Megabytes(Long(raw, "freedBytes"))}。这次录制无法再重新导出。";
        return $"原始数据已无损压缩：{Megabytes(Long(raw, "rawBytes"))} → {Megabytes(Long(raw, "archiveBytes"))}，可随时重新导出。";
    }

    private static void TryDelete(string path)
    {
        try { File.Delete(path); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    // 0.6 tool for recordings made before 0.6: archive every finished
    // recording's raw frames in one folder. Lossless and resumable.
    internal static string CompactProgressPath(string folder) => Path.Combine(folder, "compact-raw.progress.json");

    internal sealed record SpaceItem(int Count, long Bytes);
    internal sealed record Space(SpaceItem Verification, SpaceItem Diagnostics, SpaceItem Archives, SpaceItem Loose, int Unreadable);

    private static async Task<(int ExitCode, string Output, string Error)> RunFolderToolAsync(FileInfo? assembly, string operation,
        TimeSpan limit, CancellationToken cancellation, params string[] args)
    {
        string exe = FanSequenceExporter.ToolPath(assembly);
        Require(File.Exists(exe), "找不到导出工具。请把插件包里的 Tools 文件夹和插件一起完整解压。");
        var start = new ProcessStartInfo(exe) { WorkingDirectory = Path.GetDirectoryName(exe)!, UseShellExecute = false,
            CreateNoWindow = true, RedirectStandardError = true, RedirectStandardOutput = true,
            StandardErrorEncoding = Encoding.UTF8, StandardOutputEncoding = Encoding.UTF8 };
        foreach (string arg in args) start.ArgumentList.Add(arg);
        return await FanSequenceExporter.RunToolForResultAsync(start, operation, cancellation, limit).ConfigureAwait(false);
    }

    private static string LastLine((int ExitCode, string Output, string Error) run, string failure)
    {
        if (run.ExitCode != 0)
            throw new InvalidDataException(failure + (string.IsNullOrWhiteSpace(run.Error) ? run.Output : run.Error).Trim());
        return run.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).LastOrDefault() ?? "";
    }

    internal static async Task<Space> ScanSpaceAsync(FileInfo? assembly, string folder, CancellationToken cancellation) =>
        ReadSpace(LastLine(await RunFolderToolAsync(assembly, "读取占用", TimeSpan.FromMinutes(5), cancellation,
            "--scan-space", folder).ConfigureAwait(false), ""));

    internal static Space ReadSpace(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        Require(ReadString(root, "schema") == "vfx-recorder-space-v1", "整理工具和插件版本不一致，请把插件文件夹完整换成同一个包。");
        SpaceItem Item(string name) => new(ReadInt(root.GetProperty(name), "count"), Long(root.GetProperty(name), "bytes"));
        return new(Item("verification"), Item("diagnostics"), Item("archives"), Item("loose"), ReadInt(root, "unreadable"));
    }

    internal static async Task<string> CleanSpaceAsync(FileInfo? assembly, string folder, bool frames, bool pictures, CancellationToken cancellation)
    {
        string what = string.Join(",", new[] { frames ? "verification" : null, pictures ? "diagnostics" : null }.Where(k => k != null));
        Require(what.Length > 0, "没有选择要清理的内容。");
        try
        {
            return CleanText(LastLine(await RunFolderToolAsync(assembly, "清理空间", TimeSpan.FromHours(12), cancellation,
                "--clean-space", folder, "--what", what, "--progress", CompactProgressPath(folder)).ConfigureAwait(false), ""));
        }
        finally { TryDelete(CompactProgressPath(folder)); TryDelete(CompactProgressPath(folder) + ".tmp"); }
    }

    internal static string CleanText(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var r = doc.RootElement;
        int frames = ReadInt(r, "verification"), pictures = ReadInt(r, "diagnostics"), failed = ReadInt(r, "failed");
        return $"已释放 {Megabytes(Long(r, "freedBytes"))}。" + (frames > 0 ? $"删掉验证单帧 {frames} 组。" : "") +
            (pictures > 0 ? $"{pictures} 次录制去掉了参考画面。" : "") +
            (failed > 0 ? $"有 {failed} 项没有清理，保持原样（可能正被其他程序占用，或文件不完整）。" : "");
    }

    internal static async Task<string> CompactFolderAsync(FileInfo? assembly, string folder, CancellationToken cancellation)
    {
        string line;
        try
        {
            line = LastLine(await RunFolderToolAsync(assembly, "旧录制压缩", TimeSpan.FromHours(12), cancellation,
                "--compact-folder", folder, "--progress", CompactProgressPath(folder)).ConfigureAwait(false), "旧录制压缩未完成，未压缩的录制保持原样。");
        }
        finally { TryDelete(CompactProgressPath(folder)); TryDelete(CompactProgressPath(folder) + ".tmp"); }
        using var doc = JsonDocument.Parse(line);
        var r = doc.RootElement;
        int packed = ReadInt(r, "packed"), resumed = ReadInt(r, "resumed"), skipped = ReadInt(r, "skipped");
        int errors = r.TryGetProperty("errors", out var list) && list.ValueKind == JsonValueKind.Array ? list.GetArrayLength() : 0;
        long before = Long(r, "rawBytes"), after = Long(r, "archiveBytes");
        return $"已压缩 {packed + resumed} 次录制：{Megabytes(before)} → {Megabytes(after)}，释放约 {Megabytes(Math.Max(0, before - after))}。" +
            (skipped > 0 ? $"{skipped} 次原始帧不完整，已跳过。" : "") + (errors > 0 ? $"{errors} 次未压缩，原文件保持不变。" : "");
    }
}
