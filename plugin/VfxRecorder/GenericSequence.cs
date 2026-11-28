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

    internal sealed record Family(string State, int Shots, bool Blended, string[] Keys);
    internal sealed record Plan(string ComparisonPath, string ComparisonSha256, Family[] Families)
    {
        internal string[] Keys(bool includeOpaque) => Families.Where(f => includeOpaque || f.Blended)
            .SelectMany(f => f.Keys).Distinct().Take(MaxKeys).ToArray();
    }
    internal sealed record Take(FanSequenceRequest Request, string Index, string IndexSha256, int Frames,
        string[] Keys, int[] AffineMismatchFrames, string? StopReason);

    private static void Require(bool ok, string reason) { if (!ok) throw new InvalidDataException(reason); }
    private static string Hash(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));
    internal static bool IsKey(string? key) => key is { Length: 16 } && key.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');

    internal static bool Supported(JsonElement ready) => ReadFlag(ready, "genericOperationSupported") &&
        ReadInt(ready, "genericOperationMaxKeys") == MaxKeys && ReadInt(ready, "genericOperationMaxFrames") >= MaxFrames;

    // Session-scoped keys exist only in identity reports written by this game
    // process. Each comparison candidate is mapped back to the rows of the
    // changed playing samples that carried its draw state.
    internal static Plan Collect(string comparisonPath, FanProbeSession session)
    {
        byte[] bytes = ReadFile(comparisonPath, 32 * 1024 * 1024);
        using var document = JsonDocument.Parse(bytes);
        var root = document.RootElement;
        Require(ReadString(root, "session") == session.Stem,
            "这份验证报告来自另一次游戏启动。绘制标识只在同一次启动内有效，请在本次登录中重新验证。");
        Require(root.TryGetProperty("candidates", out var candidates) && candidates.ValueKind == JsonValueKind.Array,
            "验证报告中没有候选绘制。");
        var reports = new Dictionary<int, JsonDocument>();
        var families = new List<Family>();
        try
        {
            foreach (var candidate in candidates.EnumerateArray())
            {
                var state = candidate.GetProperty("state");
                var keys = new List<string>();
                int shots = 0;
                if (candidate.TryGetProperty("changedShots", out var changed) && changed.ValueKind == JsonValueKind.Array)
                {
                    foreach (var shot in changed.EnumerateArray())
                    {
                        int number = ReadInt(shot, "shotNumber"), first = ReadInt(shot, "firstSequence"), last = ReadInt(shot, "lastSequence");
                        if (number <= 0 || first <= 0 || last < first) continue;
                        if (!reports.TryGetValue(number, out var report))
                        {
                            string name = session.Stem + (number == 1 ? "" : FormattableString.Invariant($"-shot-{number}")) + ".json";
                            string path = Path.Combine(session.Directory, name);
                            if (!File.Exists(path)) continue;
                            report = JsonDocument.Parse(ReadFile(path, 32 * 1024 * 1024));
                            reports[number] = report;
                        }
                        if (!MatchesSession(report.RootElement, session, number) ||
                            !report.RootElement.TryGetProperty("events", out var events)) continue;
                        bool found = false;
                        foreach (var row in events.EnumerateArray())
                        {
                            int sequence = ReadInt(row, "sequence");
                            if (sequence < first || sequence > last || !SameState(row, state)) continue;
                            string? key = ReadString(row, "genericDrawKey");
                            if (!IsKey(key)) continue;
                            found = true;
                            if (!keys.Contains(key!)) keys.Add(key!);
                        }
                        if (found) shots++;
                    }
                }
                if (keys.Count == 0) continue;
                bool blended = state.TryGetProperty("blendEnabled", out var b) && b.ValueKind == JsonValueKind.True;
                string label = FormattableString.Invariant(
                    $"{ReadString(state, "type")} · {ReadInt(state, "elementCount")} 索引 · {(blended ? "混合" : "不混合")} · 写入掩码 {ReadInt(state, "writeMask")}");
                families.Add(new(label, shots, blended, keys.ToArray()));
            }
        }
        finally
        {
            foreach (var report in reports.Values) report.Dispose();
        }
        Require(families.Count > 0,
            "候选绘制没有通用录制标识。请确认已安装 0.5.0-dev 原生扩展，并在本次登录中重新验证。");
        return new(comparisonPath, Hash(bytes), families.ToArray());
    }

    private static bool SameState(JsonElement row, JsonElement state)
    {
        foreach (string key in new[] { "elementCount", "srcBlend", "dstBlend", "blendOp", "writeMask" })
            if (ReadInt(row, key) != ReadInt(state, key)) return false;
        return ReadString(row, "type") == ReadString(state, "type") &&
            ReadFlag(row, "blendEnabled") == ReadFlag(state, "blendEnabled");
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
