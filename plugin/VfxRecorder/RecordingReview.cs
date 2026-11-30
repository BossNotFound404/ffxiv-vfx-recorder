using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using RoundTableStudio;

namespace VfxRecorder;

internal sealed record RecordingReview(
    string Index, string IndexHash, bool Tower, string Manifest, string ManifestHash, string Image,
    double[] Seconds, int SuggestedFirst, int SuggestedLast, int Brightest, string Reason,
    string[] ScrubSheets, int Columns, int Rows, double Duration)
{
    internal static async Task<RecordingReview> PrepareAsync(FileInfo assembly, string index, string hash,
        bool tower, CancellationToken cancel)
    {
        VerifyIndex(index, hash);
        var directory = Path.ChangeExtension(index, null) + "-review";
        Directory.CreateDirectory(directory);
        if ((File.GetAttributes(directory) & FileAttributes.ReparsePoint) != 0)
            throw new InvalidDataException("请使用本地录制目录生成预览。");
        string manifest = Path.Combine(directory, "review.json");
        if (File.Exists(manifest))
        {
            // A previous attempt may have lost a thumbnail or its index during a manual file move.
            try { _ = Read(index, hash, tower, manifest); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or InvalidDataException or InvalidOperationException)
            {
                manifest = Path.Combine(directory, $"review-{Guid.NewGuid():N}.json");
            }
        }
        var command = Command(assembly, tower, index);
        command.ArgumentList.Add("--review");
        command.ArgumentList.Add(manifest);
        await FanSequenceExporter.RunToolAsync(command, "录后预览", cancel).ConfigureAwait(false);
        return Read(index, hash, tower, manifest);
    }

    internal static RecordingReview Read(string index, string hash, bool tower, string manifest)
    {
        byte[] reviewed = FanSequenceBridge.ReadFile(manifest, 4 * 1024 * 1024);
        using var json = JsonDocument.Parse(reviewed);
        var m = json.RootElement;
        int count = FanSequenceBridge.ReadInt(m, "sourceCount");
        int first = FanSequenceBridge.ReadInt(m, "suggestedFirst");
        int last = FanSequenceBridge.ReadInt(m, "suggestedLast");
        int brightest = FanSequenceBridge.ReadInt(m, "brightest");
        string? image = FanSequenceBridge.ReadString(m, "previewFile");
        if (FanSequenceBridge.ReadString(m, "schema") != "native-operation-review-v1" || FanSequenceBridge.ReadInt(m, "version") != 1 || count is < 1 or > 900 ||
            !m.TryGetProperty("durationSeconds", out var timeSpan) || timeSpan.ValueKind != JsonValueKind.Number ||
            !timeSpan.TryGetDouble(out double duration) || !double.IsFinite(duration) || duration <= 0 ||
            !string.Equals(FanSequenceBridge.ReadString(m, "nativeIndexSha256"), hash, StringComparison.OrdinalIgnoreCase) ||
            first < 0 || last < first || last >= count || brightest < 0 || brightest >= count ||
            !m.TryGetProperty("frames", out var frames) || frames.ValueKind != JsonValueKind.Array ||
            frames.GetArrayLength() != count || image is null || image != Path.GetFileName(image) ||
            image.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
            !string.Equals(Path.GetExtension(image), ".png", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("预览与本次录制的帧数、图像或索引不符。");
        string sheet = Path.Combine(Path.GetDirectoryName(manifest)!, image);
        if (!IsFile(sheet)) throw new InvalidDataException("缺少预览图，请重新生成。");
        int columns = FanSequenceBridge.ReadInt(m, "scrubColumns");
        int rows = FanSequenceBridge.ReadInt(m, "scrubRows");
        if (columns is < 1 or > 16 || rows is < 1 or > 16 ||
            !m.TryGetProperty("scrubSheets", out var sheets) || sheets.ValueKind != JsonValueKind.Array ||
            sheets.GetArrayLength() != (count + columns * rows - 1) / (columns * rows))
            throw new InvalidDataException("逐帧预览图的数量和索引不符。");
        var images = new List<string>();
        foreach (var item in sheets.EnumerateArray())
        {
            string? name = item.GetString();
            if (name is null || name != Path.GetFileName(name) || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
                !string.Equals(Path.GetExtension(name), ".png", StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("逐帧预览图文件名无效。");
            string path = Path.Combine(Path.GetDirectoryName(manifest)!, name);
            if (!IsFile(path)) throw new InvalidDataException("缺少逐帧预览图，请重新生成。");
            images.Add(path);
        }
        var seconds = new double[count];
        for (int i = 0; i < count; i++)
        {
            var f = frames[i];
            if (FanSequenceBridge.ReadInt(f, "index") != i || !f.TryGetProperty("seconds", out var time) ||
                time.ValueKind != JsonValueKind.Number || !time.TryGetDouble(out double sec) ||
                !double.IsFinite(sec) || sec < 0 || (i > 0 && sec < seconds[i - 1]))
                throw new InvalidDataException("无法核对预览中各原始帧的时间。");
            seconds[i] = sec;
        }
        return new(index, hash, tower, manifest, Convert.ToHexString(SHA256.HashData(reviewed)), sheet, seconds, first, last, brightest,
            FanSequenceBridge.ReadString(m, "selectionReason") ?? "", images.ToArray(), columns, rows, duration);
    }

    internal async Task<string> ExportAsync(FileInfo assembly, int first, int last, CancellationToken cancel)
    {
        if (first < 0 || last >= Seconds.Length || last < first)
            throw new InvalidDataException("出点必须位于入点之后或同一帧。");
        VerifyIndex(Index, IndexHash);
        // Different edits of a take can be open in AE simultaneously. Give each export its own folder.
        string revision = Guid.NewGuid().ToString("N")[..8];
        string output = Path.ChangeExtension(Index, null) + FormattableString.Invariant($"-AE-{first:D3}-{last:D3}-{revision}");
        if (!string.Equals(Convert.ToHexString(SHA256.HashData(FanSequenceBridge.ReadFile(Manifest, 4 * 1024 * 1024))),
            ManifestHash, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("预览已重新生成，请重新打开并确认入点与出点。");
        var command = Command(assembly, Tower, Index);
        if (!Tower) command.ArgumentList.Add("--out");
        command.ArgumentList.Add(output);
        command.ArgumentList.Add("--first");
        command.ArgumentList.Add(first.ToString(CultureInfo.InvariantCulture));
        command.ArgumentList.Add("--last");
        command.ArgumentList.Add(last.ToString(CultureInfo.InvariantCulture));
        command.ArgumentList.Add("--approved-review");
        command.ArgumentList.Add(Manifest);
        await FanSequenceExporter.RunToolAsync(command, "所选片段导出", cancel).ConfigureAwait(false);
        CheckExport(output, first, last);
        return output;
    }

    internal void CheckExport(string directory, int first, int last)
    {
        using var doc = JsonDocument.Parse(FanSequenceBridge.ReadFile(Path.Combine(directory, "sequence.json"), 16 * 1024 * 1024));
        var m = doc.RootElement;
        string importer = Tower ? TowerSequence.Importer : FanSequenceExporter.Importer;
        if (FanSequenceBridge.ReadString(m, "schema") != (Tower ? "tower-paced-operation-export-v1" : "fan-paced-operation-export-v2") ||
            !string.Equals(FanSequenceBridge.ReadString(m, "nativeIndexSha256"), IndexHash, StringComparison.OrdinalIgnoreCase) ||
            FanSequenceBridge.ReadString(m, "nativeIndex") != Path.GetFileName(Index) ||
            FanSequenceBridge.ReadString(m, "importer") != importer || !IsFile(Path.Combine(directory, importer)) ||
            !m.TryGetProperty("sourceRangeInclusive", out var range) || range.ValueKind != JsonValueKind.Array ||
            range.GetArrayLength() != 2 || range[0].GetInt32() != first || range[1].GetInt32() != last ||
            !m.TryGetProperty("sourceFrames", out var frames) || frames.ValueKind != JsonValueKind.Array ||
            frames.GetArrayLength() != last - first + 1)
            throw new InvalidDataException("AE 素材与选定的原始帧范围不符。");
        for (int i = 0; i < frames.GetArrayLength(); i++)
        {
            string number = (i + 1).ToString("D6", CultureInfo.InvariantCulture);
            if (FanSequenceBridge.ReadInt(frames[i], "index") != first + i ||
                !IsFile(Path.Combine(directory, "01-multiply", $"multiply_{number}.exr")) ||
                !IsFile(Path.Combine(directory, "02-add", $"add_{number}.exr")) ||
                !IsFile(Path.Combine(directory, "coverage", $"coverage_{number}.png")))
                throw new InvalidDataException($"导出的第 {i + 1} 帧缺少图层或对应了其他原始帧。");
        }
    }

    private static ProcessStartInfo Command(FileInfo assembly, bool tower, string index)
    {
        string exe = tower ? TowerSequence.ToolPath(assembly) ?? "" : FanSequenceExporter.ToolPath(assembly);
        if (!FanSequenceExporter.HasCapability(exe, tower ? "tower-export-capabilities.json" : "fan-export-capabilities.json",
            tower ? "tower-paced-operation-export-v1" : "fan-paced-operation-export-v2", "manualReviewV1"))
            throw new InvalidOperationException("请将新版主包中的整理器与插件一起完整解压，再重试。");
        var start = new ProcessStartInfo(exe)
        {
            WorkingDirectory = Path.GetDirectoryName(exe)!, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8,
        };
        if (!tower) { start.ArgumentList.Add("--paced-operations"); start.ArgumentList.Add("--index"); }
        start.ArgumentList.Add(index);
        return start;
    }

    private static void VerifyIndex(string index, string hash)
    {
        if (!string.Equals(Convert.ToHexString(SHA256.HashData(FanSequenceBridge.ReadFile(index, 4 * 1024 * 1024))),
            hash, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("原始索引在读取后发生了变化，请重新选择录制。");
    }

    private static bool IsFile(string path)
    {
        var info = new FileInfo(path);
        return info.Exists && info.Length > 0 && (info.Attributes & FileAttributes.ReparsePoint) == 0;
    }
}
