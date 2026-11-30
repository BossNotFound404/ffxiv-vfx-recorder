using System.Buffers.Binary;
using Dalamud.Plugin.Services;

namespace VfxRecorder;

internal static class PresetAssetInspection
{
    // Reversed ASCII tag bytes are stored little-endian, e.g. Ptcl is "lctP" on disk.
    private const uint AvfxTag = 0x41564658, ParticleTag = 0x5074636C;
    private const uint TextureTag = 0x00546578, DrawModeTag = 0x00524D54;
    private static readonly string[] DrawModes =
        ["Blend", "Multiply", "Add", "Subtract", "Screen", "Reverse", "Min", "Max", "Opacity"];

    internal static string Inspect(IDataManager data, string path)
    {
        string gamePath = PresetLibrary.NormalizePath(path);
        var resource = data.GetFile(gamePath)
            ?? throw new FileNotFoundException("本地游戏数据中未找到该 AVFX。", gamePath);
        return InspectBytes(resource.Data);
    }

    internal static string InspectBytes(ReadOnlySpan<byte> bytes)
    {
        int offset = 0;
        var root = ReadChunk(bytes, ref offset, out uint tag);
        if (tag != AvfxTag || offset != bytes.Length)
            throw new InvalidDataException("文件应仅包含一个 AVFX 根块。");

        int particles = 0, textures = 0, missingMode = 0;
        var modeCounts = new SortedDictionary<int, int>();
        int childOffset = 0;
        while (childOffset < root.Length)
        {
            var child = ReadChunk(root, ref childOffset, out tag);
            if (tag == TextureTag)
                textures++;
            else if (tag == ParticleTag)
            {
                particles++;
                if (ReadDrawMode(child) is int mode)
                    modeCounts[mode] = modeCounts.GetValueOrDefault(mode) + 1;
                else
                    missingMode++;
            }
        }

        var modes = new List<string>();
        foreach (var (mode, count) in modeCounts)
        {
            string name = mode >= 0 && mode < DrawModes.Length ? DrawModes[mode] : $"未知（RMT={mode}）";
            modes.Add($"{name} × {count}");
        }
        if (missingMode > 0)
            modes.Add($"未指定 RMT × {missingMode}");

        string modeSummary = modes.Count == 0 ? "无粒子定义" : string.Join("、", modes);
        return $"本地 AVFX 定义：纹理槽 {textures} 个，粒子定义 {particles} 个。\n"
             + $"粒子混合方式：{modeSummary}。\n实际绘制和录制兼容性需在游戏中验证。";
    }

    private static int? ReadDrawMode(ReadOnlySpan<byte> particle)
    {
        int offset = 0;
        int? mode = null;
        while (offset < particle.Length)
        {
            var field = ReadChunk(particle, ref offset, out uint tag);
            if (tag != DrawModeTag) continue;
            if (mode.HasValue || field.Length != sizeof(int))
                throw new InvalidDataException("粒子的 RMT 混合字段重复或长度无效。");
            mode = BinaryPrimitives.ReadInt32LittleEndian(field);
        }
        return mode;
    }

    internal static ReadOnlySpan<byte> ReadChunk(ReadOnlySpan<byte> parent, ref int offset, out uint tag)
    {
        if (parent.Length - offset < 8)
            throw new InvalidDataException("AVFX 数据块头部不完整。");
        var header = parent[offset..];
        tag = BinaryPrimitives.ReadUInt32LittleEndian(header);
        uint size = BinaryPrimitives.ReadUInt32LittleEndian(header[4..]);
        long alignedSize = (size + 3L) & ~3L;
        if (alignedSize > header.Length - 8)
            throw new InvalidDataException("AVFX 数据块或其对齐填充超出父块边界。");
        offset += 8 + (int)alignedSize;
        return header.Slice(8, (int)size);
    }
}
