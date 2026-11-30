using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using RoundTableStudio;

namespace VfxRecorder;

internal sealed record PresetTextureJoin(string Report, string Receipt, string Summary)
{
    internal static async Task<PresetTextureJoin> CheckAsync(FileInfo assembly, AuthoredTextureManifest manifest,
        string report, CancellationToken token)
    {
        if (!Path.IsPathFullyQualified(report) || !string.Equals(Path.GetExtension(report), ".json", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("请选择原始绘制报告的 JSON 文件。");
        string exe = Path.Combine(FanSequenceExporter.PluginDirectory(assembly), "DrawReview", "VfxDrawReview.exe");
        if (!FanSequenceExporter.HasCapability(exe, "draw-review-capabilities.json", "draw-pair-review-v1", "textureJoinV1"))
            throw new InvalidOperationException("当前 DrawReview 工具未提供纹理核对。请完整解压匹配的录制器主包。");
        string receipt = Path.Combine(Path.GetDirectoryName(manifest.Path)!, $"texture-join-{Guid.NewGuid():N}.json");
        using var native = File.OpenRead(report);
        if (native.Length is <= 0 or > 32 * 1024 * 1024) throw new InvalidDataException("原始绘制报告大小超出检查工具支持的范围。");
        string hash = Convert.ToHexStringLower(await SHA256.HashDataAsync(native, token).ConfigureAwait(false));
        var cmd = new ProcessStartInfo(exe) {
            WorkingDirectory = Path.GetDirectoryName(exe)!, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true, StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (var arg in new[] { "texture-join", manifest.Path, report, "-o", receipt }) cmd.ArgumentList.Add(arg);
        await FanSequenceExporter.RunToolAsync(cmd, "绘制纹理核对", token).ConfigureAwait(false);
        using var receiptFile = File.OpenRead(receipt);
        using var doc = JsonDocument.Parse(receiptFile);
        var result = doc.RootElement;
        int count = result.GetProperty("matchedBindings").GetInt32();
        string? status = result.GetProperty("status").GetString();
        string?[] paths = result.GetProperty("matchingTexturePaths").EnumerateArray().Select(s => s.GetString()).ToArray();
        if (result.GetProperty("schema").GetString() != "authored-bound-texture-join-v1"
            || result.GetProperty("sourceReportSha256").GetString() != hash || result.GetProperty("manifestSha256").GetString() != manifest.Sha256
            || count < 0 || paths.Any(string.IsNullOrWhiteSpace) || status is not ("matched" or "no_match" or "unavailable")
            || (status == "matched") != (count > 0) || (status == "matched") != (paths.Length > 0))
            throw new InvalidDataException("纹理结果与所选报告或清单不符。");
        string summary = status switch {
            "matched" => $"{count} 个着色器绑定命中所选 AVFX 的 {paths.Length} 条纹理路径。共享纹理也会命中，归属仍需结合其他绘制证据。\n"
                       + string.Join("、", paths.Take(4).Select(p => Path.GetFileName(p))) + (paths.Length > 4 ? " …" : ""),
            "no_match" => "已核对保存的纹理内容，未命中所选 AVFX 的纹理。",
            _ => "这份绘制报告或本地清单缺少可比较的纹理数据。",
        };
        return new(report, receipt, summary);
    }
}
