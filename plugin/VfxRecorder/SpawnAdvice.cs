using System.Buffers.Binary;

namespace VfxRecorder;

internal static class AvfxChunks
{
    internal static ReadOnlySpan<byte> Read(ReadOnlySpan<byte> parent, ref int offset, out uint tag)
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

// Where an effect belongs, read from the effect itself. Its binders say what it hangs on: area
// markers (vfx/omen) have none and are placed in the scene, monster actions and markers above a
// character have one, and a tether has a start and a goal on two characters.
internal sealed record SpawnAdvice(PresetSpawn Spawn, string Reason, bool TwoEnds = false)
{
    private const uint Root = 0x41564658, Binder = 0x42696E64, BinderKind = 0x426E5672, Goal = 0x50727047;   // AVFX, Bind, BnVr, PrpG

    internal static SpawnAdvice FromEffect(ReadOnlySpan<byte> avfx)
    {
        int offset = 0, binders = 0;
        var root = AvfxChunks.Read(avfx, ref offset, out uint tag);
        if (tag != Root) throw new InvalidDataException("文件不是 AVFX。");
        bool twoEnds = false;
        for (offset = 0; offset < root.Length;)
        {
            var child = AvfxChunks.Read(root, ref offset, out tag);
            if (tag != Binder) continue;
            binders++;
            bool line = false, goal = false;
            for (int at = 0; at < child.Length;)
            {
                var field = AvfxChunks.Read(child, ref at, out tag);
                if (tag == BinderKind && field.Length == sizeof(int)) line = BinaryPrimitives.ReadInt32LittleEndian(field) == 1;
                else if (tag == Goal) goal = true;
            }
            twoEnds |= line && goal;
        }
        if (binders == 0) return new(PresetSpawn.Ground, "特效文件里没有角色挂点，是放在场地上的。");
        return twoEnds
            ? new(PresetSpawn.Self, "这是连接两个角色的连线。VFXEditor 会把两端放在同一个角色上，可能看不到完整的线。", true)
            : new(PresetSpawn.Self, "特效文件里有角色挂点，要挂在角色身上。想挂到 Boss 或木人上，先选中它再用「目标」。");
    }

    // Only when the effect cannot be read.
    internal static SpawnAdvice FromPath(string path) => path.StartsWith("vfx/omen/", StringComparison.Ordinal)
        ? new(PresetSpawn.Ground, "没能读取特效文件，按路径推荐：地面范围提示。")
        : new(PresetSpawn.Self, "没能读取特效文件，按路径推荐：多数技能特效挂在角色身上。");
}
