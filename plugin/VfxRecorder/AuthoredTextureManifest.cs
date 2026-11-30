using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace VfxRecorder;

internal sealed record AuthoredTextureManifest(string Path, string Sha256, string Summary, int ComparableSlots, int TotalSlots)
{
    private const string Schema = "sqpack-avfx-texture-evidence-v1";
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true, PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
    private sealed record Mip(int Level, int Width, int Height, int Bytes, int Offset, string Sha256);
    private sealed record Texture(uint Format, string Storage, int Width, int Height, int Levels, List<Mip> Mips);
    private sealed record Slot(int Index, string? Path, string Encoding, Texture? Texture, string? Reason);

    internal static async Task<AuthoredTextureManifest> CreateAsync(string gamePath, string gameBuild, string configDirectory,
        Func<string, CancellationToken, Task<byte[]?>> read, CancellationToken token)
    {
        gamePath = PresetLibrary.NormalizePath(gamePath);
        var bytes = await read(gamePath, token).ConfigureAwait(false) ?? throw new FileNotFoundException("找不到所选 AVFX。", gamePath);
        string summary = PresetAssetInspection.InspectBytes(bytes);
        var paths = TexturePaths(bytes);
        var slots = new List<Slot>(paths.Count);
        var cache = new Dictionary<string, (Texture? Texture, string? Reason)>(StringComparer.Ordinal);
        foreach (var path in paths)
        {
            token.ThrowIfCancellationRequested();
            if (path == null)
            {
                slots.Add(new(slots.Count, null, "unsupported-nonpath-payload", null, "unrecognized-texture-reference"));
                continue;
            }
            if (!cache.TryGetValue(path, out var value))
            {
                try
                {
                    var data = await read(path, token).ConfigureAwait(false);
                    value = data == null ? (null, "missing-texture") : Fingerprint(data);
                }
                catch (Exception ex) when (ex is IOException or InvalidDataException or OverflowException or NotSupportedException)
                {
                    value = (null, "unreadable-texture");
                }
                cache.Add(path, value);
            }
            slots.Add(new(slots.Count, path, "direct-nul-terminated-utf8", value.Texture, value.Reason));
        }
        var result = new { schema = Schema, gameVersion = gameBuild, assets = new[] { new { path = gamePath, sha256 = Hash(bytes), slots } } };
        var encoded = JsonSerializer.SerializeToUtf8Bytes(result, Json);
        string digest = Hash(encoded);
        string folder = System.IO.Path.Combine(configDirectory, "texture-evidence");
        string output = System.IO.Path.Combine(folder, digest + ".json");
        Directory.CreateDirectory(folder);
        token.ThrowIfCancellationRequested();
        if (!File.Exists(output))
        {
            string temp = System.IO.Path.Combine(folder, $".{Guid.NewGuid():N}.tmp");
            try
            {
                await File.WriteAllBytesAsync(temp, encoded, token).ConfigureAwait(false);
                try { File.Move(temp, output); }
                catch (IOException) when (File.Exists(output)) { }
            }
            finally { File.Delete(temp); }
        }
        using var stream = File.OpenRead(output);
        if (!SHA256.HashData(stream).AsSpan().SequenceEqual(Convert.FromHexString(digest)))
            throw new InvalidDataException("现有纹理清单与本次解析不符。");
        return new(output, digest, summary, slots.Count(s => s.Texture != null), slots.Count);
    }

    private static string Hash(ReadOnlySpan<byte> bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

    private static List<string?> TexturePaths(ReadOnlySpan<byte> bytes)
    {
        int outer = 0, offset = 0;
        var root = PresetAssetInspection.ReadChunk(bytes, ref outer, out uint tag);
        if (tag != 0x41564658 || outer != bytes.Length) throw new InvalidDataException("AVFX 根块无效。");
        var paths = new List<string?>();
        while (offset < root.Length)
        {
            var field = PresetAssetInspection.ReadChunk(root, ref offset, out tag);
            if (tag != 0x00546578) continue;
            string? path = null;
            if (field.Length is > 1 and <= 261 && field[^1] == 0 && !field[..^1].Contains((byte)0))
            {
                try
                {
                    var text = StrictUtf8.GetString(field[..^1]);
                    if ((text.EndsWith(".atex", StringComparison.Ordinal) || text.EndsWith(".tex", StringComparison.Ordinal))
                        && text.Split('/').All(s => s.Length > 0 && s is not ("." or ".."))
                        && text.All(c => char.IsAsciiLetterOrDigit(c) || c is '/' or '_' or '-' or '.')) path = text;
                }
                catch (DecoderFallbackException) { }
            }
            paths.Add(path);
        }
        return paths;
    }

    private static (Texture?, string?) Fingerprint(ReadOnlySpan<byte> data)
    {
        if (data.Length < 80) return (null, "truncated-header");
        uint flags = BinaryPrimitives.ReadUInt32LittleEndian(data), format = BinaryPrimitives.ReadUInt32LittleEndian(data[4..]);
        int width = BinaryPrimitives.ReadUInt16LittleEndian(data[8..]), height = BinaryPrimitives.ReadUInt16LittleEndian(data[10..]);
        int depth = BinaryPrimitives.ReadUInt16LittleEndian(data[12..]), levels = data[14] & 0x7F;
        if ((flags & 0x13C00000) != 0x800000 || (flags & 0x4000000) != 0 || depth != 1 || data[15] != 0)
            return (null, "unsupported-layout");
        string? storage = format switch { 0x3420 => "BC1", 0x3430 => "BC2", 0x3431 => "BC3", 0x1131 => "A8", 0x1450 => "BGRA8", _ => null };
        if (storage == null) return (null, "unsupported-format");
        if (width == 0 || height == 0 || levels is < 1 or > 13) return (null, "invalid-geometry");
        var mips = new List<Mip>(levels);
        int previousEnd = 80;
        for (int level = 0; level < levels; level++)
        {
            int w = Math.Max(1, width >> level), h = Math.Max(1, height >> level);
            int size = checked(storage switch {
                "BC1" => ((w+3)/4)*((h+3)/4)*8, "BC2" or "BC3" => ((w+3)/4)*((h+3)/4)*16,
                "BGRA8" => w*h*4, _ => w*h,
            });
            uint offset = BinaryPrimitives.ReadUInt32LittleEndian(data[(28+4*level)..]);
            if (offset < previousEnd || offset + (long)size > data.Length) return (null, "truncated-or-overlapping-mip");
            mips.Add(new(level, w, h, size, (int)offset, Hash(data.Slice((int)offset, size))));
            previousEnd = (int)offset + size;
        }
        return (new(format, storage, width, height, levels, mips), null);
    }
}
