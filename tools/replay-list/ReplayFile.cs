using System.Buffers.Binary;
using System.Text;

namespace ReplayList;

internal readonly record struct Segment(ushort Opcode, ushort Length, uint Ms, uint Actor, int Offset);
internal readonly record struct Chapter(uint Type, uint Ms);

// A duty recording: a header, up to 64 chapters, then what the server sent, each with its time and the
// object it is about. Only read, never written.
internal sealed class ReplayFile
{
    internal const int DataStart = 0x36C;
    private const int ChapterStart = 0x68, MaxChapters = 64;
    internal const uint Restart = 2, Countdown = 1, Begin = 5;
    private const ushort RsvOpcode = 0xF001;   // the recorder's own, the same in every version

    internal byte[] Data { get; }
    internal uint Build { get; }
    internal ushort Duty { get; }
    internal List<Chapter> Chapters { get; } = [];
    internal List<Segment> Segments { get; } = [];
    // Names the game keeps out of its files; the server sends them on entering, so the recording has them.
    internal Dictionary<string, string> HiddenNames { get; } = new(StringComparer.Ordinal);
    internal bool Complete { get; }

    internal static (uint Build, ushort Duty)? ReadHeader(ReadOnlySpan<byte> head) =>
        head.Length >= 0x22 && head[..12].SequenceEqual("FFXIVREPLAY\0"u8)
            ? (BinaryPrimitives.ReadUInt32LittleEndian(head[0x10..]), BinaryPrimitives.ReadUInt16LittleEndian(head[0x20..])) : null;

    internal ReplayFile(byte[] data)
    {
        Data = data;
        if (ReadHeader(data) is not { } head || data.Length < DataStart) throw new InvalidDataException("这不是副本录像文件。");
        (Build, Duty) = head;
        int count = (int)Math.Min(U32(ChapterStart), MaxChapters);
        for (int i = 0; i < count; i++) Chapters.Add(new(U32(ChapterStart + 4 + 12 * i), U32(ChapterStart + 12 + 12 * i)));
        int at = DataStart;
        while (at + 12 <= data.Length)
        {
            var segment = new Segment(U16(at), U16(at + 2), U32(at + 4), U32(at + 8), at + 12);
            if (segment.Offset + segment.Length > data.Length) break;
            at = segment.Offset + segment.Length;
            if (segment.Opcode == RsvOpcode && segment.Length > 52) ReadHiddenName(segment);
            else Segments.Add(segment);
        }
        Complete = at == data.Length;
    }

    private void ReadHiddenName(Segment s)
    {
        int length = (int)Math.Min(U32(s.Offset), (uint)s.Length - 52);
        string key = Encoding.UTF8.GetString(Data, s.Offset + 4, 48).TrimEnd('\0');
        string value = Encoding.UTF8.GetString(Data, s.Offset + 52, length).TrimEnd('\0');
        if (key.StartsWith("_rsv_", StringComparison.Ordinal) && value.Length > 0) HiddenNames[key] = value;
    }

    internal ushort U16(int at) => BinaryPrimitives.ReadUInt16LittleEndian(Data.AsSpan(at));
    internal uint U32(int at) => BinaryPrimitives.ReadUInt32LittleEndian(Data.AsSpan(at));
    internal float F32(int at) => BinaryPrimitives.ReadSingleLittleEndian(Data.AsSpan(at));
}
