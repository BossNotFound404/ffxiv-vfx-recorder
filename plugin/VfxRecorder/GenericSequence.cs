using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using RoundTableStudio;
using static RoundTableStudio.FanSequenceBridge;

namespace VfxRecorder;

// 0.5.0-dev generic affine recording: select the draws that a same-session
// preset comparison found, replay them natively onto black/white/gray plates
// for every paced 60 fps frame, and export multiply/add EXR sequences.
internal static class GenericSequence
{
    internal const int MaxKeys = 16, DefaultFrames = 240, MaxFrames = 360;
    internal const string Importer = "导入通用特效序列.jsx";
    private const int IndexLimit = 8 * 1024 * 1024;

    // One session-scoped generic key seen in changed playing samples and in
    // none of the empty samples. Default selection: blended full-RGB draws seen
    // in at least two changed samples.
    internal sealed record KeyInfo(string Key, string Label, int Shots, bool Blended, int WriteMask, bool Default);
    internal sealed record Plan(string ComparisonPath, string ComparisonSha256, KeyInfo[] Keys)
    {
        internal string[] Defaults() => Keys.Where(k => k.Default).Select(k => k.Key).Take(MaxKeys).ToArray();
    }
    internal sealed record Take(FanSequenceRequest Request, string Index, string IndexSha256, int Frames,
        string[] Keys, int[] AffineMismatchFrames, string? StopReason);

    private static void Require(bool ok, string reason) { if (!ok) throw new InvalidDataException(reason); }
    private static string Hash(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));
    internal static bool IsKey(string? key) => key is { Length: 16 } && key.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');

    internal static bool Supported(JsonElement ready) => ReadFlag(ready, "genericOperationSupported") &&
        ReadInt(ready, "genericOperationMaxKeys") == MaxKeys && ReadInt(ready, "genericOperationMaxFrames") >= MaxFrames;

    // Session-scoped keys exist only in identity reports written by this game
    // process. Particle emitters change their element count every frame, so
    // candidates are generic keys present in changed playing samples and absent
    // from every empty sample, not draw states.
    internal static Plan Collect(string comparisonPath, FanProbeSession session)
    {
        byte[] bytes = ReadFile(comparisonPath, 32 * 1024 * 1024);
        using var document = JsonDocument.Parse(bytes);
        var root = document.RootElement;
        Require(ReadString(root, "session") == session.Stem,
            "这份验证报告来自另一次游戏启动。绘制标识只在同一次启动内有效，请在本次登录中重新验证。");
        bool hasEmpty = root.TryGetProperty("empty", out var empty), hasPlaying = root.TryGetProperty("playing", out var playing);
        Require(hasEmpty && hasPlaying && empty.ValueKind == JsonValueKind.Array && playing.ValueKind == JsonValueKind.Array,
            "验证报告缺少空场或播放样本。");
        int[] emptyShots = empty.EnumerateArray().Select(s => ReadInt(s, "shotNumber")).ToArray();
        int[] changedShots = playing.EnumerateArray().Where(s => ReadFlag(s, "visibleChange"))
            .Select(s => ReadInt(s, "shotNumber")).ToArray();
        Require(emptyShots.Length > 0 && changedShots.Length > 0, "验证报告没有可比较的空场或变化样本。");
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
                if (!IsKey(key) || emptyKeys.Contains(key!)) continue;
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
            string label = FormattableString.Invariant(
                $"{pair.Key[..8]} · {counts} 索引 · {(blended ? "混合" : "不混合")} · 掩码 {mask} · {pair.Value.Shots}/{changedShots.Length} 张变化样本");
            return new KeyInfo(pair.Key, label, pair.Value.Shots, blended, mask, blended && mask == 15 && pair.Value.Shots >= 2);
        }).OrderByDescending(k => k.Default).ThenByDescending(k => k.Blended).ThenByDescending(k => k.Shots)
          .ThenBy(k => k.Key, StringComparer.Ordinal).Take(32).ToArray();
        Require(keys.Length > 0,
            "播放样本中没有空场未出现的通用录制标识。请确认已安装 0.5.0-dev 原生扩展，并在本次登录中重新验证。");
        return new(comparisonPath, Hash(bytes), keys);
    }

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
        CancellationToken cancellation, Func<bool> stopRequested, Action started)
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
        Require(Supported(ready.Value.Notice), "当前采集扩展不支持通用试录。请安装 0.5.0-dev 原生扩展并重启游戏。");
        var request = ready.Value.Request with { ManualStop = true, RequestedFrames = frames, Paced60 = true };
        string command = request.Token + FormattableString.Invariant($":generic-manual60:{frames}:") + string.Join(',', keys);
        WriteArmFile(request, command, false);
        started();
        await AwaitReportFileAsync(request, CaptureTimeout, cancellation, null, null, stopRequested).ConfigureAwait(false);
        return ReadCompleted(request, keys, frames);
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
        Require(status == "complete", $"原生通用录制未完成（{status}）。");
        var recorded = report.GetProperty("genericKeys").EnumerateArray().Select(k => k.GetString()).ToArray();
        Require(recorded.SequenceEqual(keys) && ReadInt(report, "requestedFrames") == frames &&
            ReadString(report, "samplingMode") == PacedSamplingMode && ReadString(report, "captureExtent") == "full_target",
            "通用录制记录的标识、帧数或采样方式不符。");
        var rows = report.GetProperty("frames");
        var mismatch = rows.EnumerateArray().Where(f => ReadFlag(f, "affineMismatch")).Select(f => ReadInt(f, "index")).ToArray();
        return new(request, request.Report, Hash(bytes), rows.GetArrayLength(), keys, mismatch, ReadString(report, "stopReason"));
    }

    internal static async Task<string> ExportAsync(FileInfo? assembly, Take take, CancellationToken cancellation)
    {
        string exe = FanSequenceExporter.ToolPath(assembly);
        Require(File.Exists(exe), "缺少全画幅整理工具 FanExport。");
        string output = Path.Combine(take.Request.Session.Directory, Path.GetFileNameWithoutExtension(take.Index) + "-generic-AE");
        Require(!Directory.Exists(output), "该录制已导出过。");
        var start = new ProcessStartInfo(exe) { WorkingDirectory = Path.GetDirectoryName(exe)!, UseShellExecute = false,
            CreateNoWindow = true, RedirectStandardError = true, RedirectStandardOutput = true,
            StandardErrorEncoding = Encoding.UTF8, StandardOutputEncoding = Encoding.UTF8 };
        foreach (string arg in new[] { "--index", take.Index, "--out", output, "--paced-operations" }) start.ArgumentList.Add(arg);
        var run = await FanSequenceExporter.RunToolForResultAsync(start, "通用序列导出", cancellation).ConfigureAwait(false);
        if (run.ExitCode != 0)
            throw new InvalidDataException("通用序列未导出。" + (string.IsNullOrWhiteSpace(run.Error) ? run.Output : run.Error).Trim());
        using var manifest = JsonDocument.Parse(ReadFile(Path.Combine(output, "sequence.json"), 16 * 1024 * 1024));
        var m = manifest.RootElement;
        Require(ReadString(m, "schema") == "generic-paced-operation-export-v1" && ReadString(m, "nativeIndexSha256") == take.IndexSha256 &&
            ReadString(m, "importer") == Importer && File.Exists(Path.Combine(output, Importer)),
            "导出目录与本次录制不符。");
        return output;
    }
}
