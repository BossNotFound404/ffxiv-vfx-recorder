using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using RoundTableStudio;
using static RoundTableStudio.FanSequenceBridge;

namespace VfxRecorder;

internal sealed record FrozenDrawControls(string Tool, string Replay, string ReplaySha256)
{
    internal sealed record Result(string Status, string? Folder = null, string? ReceiptSha256 = null, string? Detail = null,
        bool HasExrLayers = false);
    internal sealed record Source(string Path, string ReportSha256, int Ordinal, string Packet, string Before, string After);

    internal static FrozenDrawControls? Find(FileInfo assembly, string capability = "frozenControlV1")
    {
        string folder = System.IO.Path.Combine(FanSequenceExporter.PluginDirectory(assembly), "DrawReview");
        string tool = System.IO.Path.Combine(folder, "VfxDrawReview.exe");
        const string marker = "draw-review-capabilities.json";
        if (!FanSequenceExporter.HasCapability(tool, marker, "draw-pair-review-v1", capability)) return null;
        try
        {
            using var metadata = JsonDocument.Parse(ReadFile(System.IO.Path.Combine(folder, marker), 4096));
            string? digest = ReadString(metadata.RootElement, "replayExeSha256");
            string replay = System.IO.Path.Combine(folder, "replay_draw_packet.exe");
            if (!IsDigest(digest) || !File.Exists(replay) || !Same(HashFile(replay), digest)) return null;
            return new(tool, replay, digest!.ToLowerInvariant());
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or InvalidDataException) { return null; }
    }

    internal static bool IsDigest(string? value) => value?.Length == 64 && value.All(char.IsAsciiHexDigit);
    private static bool Same(string? a, string? b) => IsDigest(a) && string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
    private static string HashFile(string path)
    {
        if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) throw new InvalidDataException("不能核对链接文件。");
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream));
    }

    internal static Source? ReadPacket(string path, string sourceHash, JsonElement frame, int ordinal, out string status)
    {
        status = "not_requested";
        if (!ReadFlag(frame.GetProperty("drawPair"), "packetRequested")) return null;
        var pixels = frame.GetProperty("events")[ordinal - 1].GetProperty("pixelCapture");
        if (!pixels.TryGetProperty("drawPacket", out var packet)) { status = "missing_packet"; return null; }
        status = ReadString(packet, "status") ?? "missing_packet_status";
        if (status != "captured") return null;
        string? packetHash = ReadString(packet, "sha256");
        string? beforeHash = ReadString(packet, "beforeSha256");
        string? afterHash = ReadString(packet, "afterSha256");
        if (!IsDigest(packetHash) || !IsDigest(beforeHash) || !IsDigest(afterHash) ||
            ReadString(packet, "inputPolicy") != "reflected-bound-immutable-textures-v1")
        { status = "missing_packet_provenance"; return null; }
        return new(path, sourceHash, ordinal, packetHash!, beforeHash!, afterHash!);
    }

    internal async Task<Result> VerifyAsync(Source selected, string parent, CancellationToken token)
    {
        string folder = System.IO.Path.Combine(parent, $"frozen-{Guid.NewGuid():N}");
        var cmd = new ProcessStartInfo(Tool)
        {
            WorkingDirectory = System.IO.Path.GetDirectoryName(Tool)!,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        foreach (var arg in new[] { "frozen-control", "produce", selected.Path, "-o", folder, "--replay", Replay, "--trusted-replay-sha256", ReplaySha256 }) cmd.ArgumentList.Add(arg);
        var run = await FanSequenceExporter.RunToolForResultAsync(cmd, "冻结绘制换底对照", token).ConfigureAwait(false);
        if (run.ExitCode is not (0 or 2))
        {
            string diagnostic = string.IsNullOrWhiteSpace(run.Error) ? run.Output.Trim() : run.Error.Trim();
            return new("failed", Detail: diagnostic.Length > 0 ? diagnostic : $"换底对照工具退出，代码 {run.ExitCode}。");
        }
        using var summary = JsonDocument.Parse(run.Output);
        string? anchor = ReadString(summary.RootElement, "receiptSha256");
        byte[] bytes = ReadFile(System.IO.Path.Combine(folder, "receipt.json"), 2 * 1024 * 1024);
        if (!Same(Convert.ToHexString(SHA256.HashData(bytes)), anchor)) throw new InvalidDataException("换底对照回执摘要不符。");
        using var receipt = JsonDocument.Parse(bytes);
        var root = receipt.RootElement;
        var source = root.GetProperty("source");
        var hashes = source.GetProperty("nativeSha256");
        var numbers = root.GetProperty("verification");
        string expected = run.ExitCode == 0 ? "verified_tested_frozen_rgb" : "not_verified";
        if (ReadString(root, "schema") != "private-frozen-packet-check-v1" || !Same(ReadString(root, "trustedReplaySha256"), ReplaySha256) ||
            !Same(ReadString(source, "reportSha256"), selected.ReportSha256) || ReadInt(source, "ordinal") != selected.Ordinal ||
            !Same(ReadString(hashes, "packet"), selected.Packet) || !Same(ReadString(hashes, "before"), selected.Before) ||
            !Same(ReadString(hashes, "after"), selected.After) || ReadString(numbers, "status") != expected ||
            ReadString(summary.RootElement, "status") != expected)
            throw new InvalidDataException("换底对照回执与本次绘制、输入或状态不符。");
        string coefficients = System.IO.Path.Combine(folder, "coefficients.npz");
        bool hasExrLayers = false;
        if (run.ExitCode == 0)
        {
            if (ReadString(numbers, "original") != "captured_after_matched" || !ReadFlag(numbers, "texturedOnSupport") ||
                ReadInt(numbers, "changedBackgroundPixelsOnSupport") < 2 || ReadInt(numbers, "outlierPixels") != 0 ||
                ReadInt(numbers, "destinationAlpha") != 1 || !Same(HashFile(coefficients), ReadString(root, "coefficientsSha256")))
                throw new InvalidDataException("冻结输入的纹理底图、原底或系数未通过核对。");
            if (root.TryGetProperty("exrSha256", out var layers) && layers.ValueKind != JsonValueKind.Null)
            {
                foreach (string name in new[] { "01-multiply.exr", "02-add.exr" })
                    if (!Same(HashFile(System.IO.Path.Combine(folder, name)), ReadString(layers, name)))
                        throw new InvalidDataException($"换底 EXR 与本次回执不符。{name}");
                hasExrLayers = true;
            }
        }
        else if (File.Exists(coefficients)) throw new InvalidDataException("未通过的结果含有系数文件。");
        return new(expected, System.IO.Path.GetFileName(folder), anchor, HasExrLayers: hasExrLayers);
    }
}
