using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using RoundTableStudio;

namespace VfxRecorder;

internal sealed record SavedDrawReview(string Source, string Folder, string Status, string Reason, int ValidPixels, int TotalPixels)
{
    private const string Protocol = "draw-pair-review-v1";
    private static readonly string[] Layers = ["01-multiply.exr", "02-add.exr"];

    internal static async Task<SavedDrawReview> RunAsync(FileInfo assembly, string source, CancellationToken cancellation, string? outputParent = null)
    {
        if (!Path.IsPathFullyQualified(source) || !string.Equals(Path.GetExtension(source), ".json", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("请选择原始绘制报告的 JSON 文件。");
        if (outputParent != null && (!Path.IsPathFullyQualified(outputParent) || !Directory.Exists(outputParent)))
            throw new DirectoryNotFoundException("找不到保存本次绘制检查的目录。");
        string tool = Path.Combine(FanSequenceExporter.PluginDirectory(assembly), "DrawReview", "VfxDrawReview.exe");
        if (!FanSequenceExporter.HasCapability(tool, "draw-review-capabilities.json", Protocol))
            throw new InvalidOperationException("找不到匹配的逐绘制检查工具。请将主包中的 DrawReview 文件夹与插件一起完整解压。");

        using var input = File.OpenRead(source);
        string sourceHash = Convert.ToHexString(await SHA256.HashDataAsync(input, cancellation).ConfigureAwait(false));
        string folder = Path.Combine(outputParent ?? Path.GetDirectoryName(source)!, $"draw-review-{Guid.NewGuid():N}");
        var command = new ProcessStartInfo(tool)
        {
            WorkingDirectory = Path.GetDirectoryName(tool)!, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8,
        };
        command.ArgumentList.Add(source);
        command.ArgumentList.Add("-o");
        command.ArgumentList.Add(folder);
        await FanSequenceExporter.RunToolAsync(command, "逐绘制检查", cancellation).ConfigureAwait(false);
        return await ReadResultAsync(source, sourceHash, folder, cancellation).ConfigureAwait(false);
    }

    internal static async Task<SavedDrawReview> ReadResultAsync(string source, string sourceHash, string folder, CancellationToken cancellation)
    {
        using var json = JsonDocument.Parse(FanSequenceBridge.ReadFile(Path.Combine(folder, "review.json"), 1024 * 1024));
        var root = json.RootElement;
        string? status = FanSequenceBridge.ReadString(root, "status");
        string? reason = FanSequenceBridge.ReadString(root, "reason");
        int valid = FanSequenceBridge.ReadInt(root, "validPixels");
        int total = FanSequenceBridge.ReadInt(root, "totalPixels");
        if (FanSequenceBridge.ReadString(root, "schema") != Protocol ||
            !string.Equals(sourceHash, FanSequenceBridge.ReadString(root, "sourceSha256"), StringComparison.OrdinalIgnoreCase) ||
            status is not ("complete" or "partial" or "unsupported") || string.IsNullOrWhiteSpace(reason) ||
            valid < 0 || total < valid || status == "complete" && (total == 0 || valid != total) ||
            status == "partial" && (valid == 0 || valid == total))
            throw new InvalidDataException("检查结果与所选绘制报告或像素数不符。");

        foreach (string name in Layers)
        {
            var file = new FileInfo(Path.Combine(folder, name));
            if (status != "complete")
            {
                if (file.Exists) throw new InvalidDataException("未通过完整检查的报告目录中含有图层，请重新检查。");
                continue;
            }
            if (!file.Exists || file.Length == 0 || (file.Attributes & FileAttributes.ReparsePoint) != 0 ||
                !root.TryGetProperty("outputSha256", out var hashes) || FanSequenceBridge.ReadString(hashes, name) is not { } expected)
                throw new InvalidDataException($"检查结果缺少图层或文件摘要。{name}");
            using var stream = file.OpenRead();
            string hash = Convert.ToHexString(await SHA256.HashDataAsync(stream, cancellation).ConfigureAwait(false));
            if (!string.Equals(hash, expected, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException($"图层文件与检查报告不符。{name}");
        }
        return new(source, folder, status, reason, valid, total);
    }
}
