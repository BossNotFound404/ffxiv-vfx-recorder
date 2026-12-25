using System.Buffers.Binary;
using System.Text;

namespace ReplayList;

// One command of a scene file's timeline to one of the objects placed in that file.
// Fade: the seconds a sound takes to come or go.
internal sealed record StageCommand(uint Object, StageAction Action, int Frame, double Fade = 0);
internal enum StageAction { Show, Hide, Fade, Switch, Sound, Quiet }
internal sealed record StageTimeline(string Name, IReadOnlyList<StageCommand> Commands);

// A scene file (.sgb) carries named timelines that show and hide its parts: a pool that shrinks has one for
// the full size and one for the small. What the commands do was worked out by comparing 786 scene files.
internal static class SceneStages
{
    internal const double FramesPerSecond = 30;
    private const int Header = 0x14, Entry = 0x2C, MostTimelines = 256;

    // Nothing for a file without timelines, or one that is not laid out as expected.
    internal static IReadOnlyList<StageTimeline> Read(byte[] file)
    {
        try
        {
            int at = Header + I32(file, 0x24), first = at + I32(file, at), count = I32(file, at + 4);
            if (count is < 0 or > MostTimelines) return [];
            var found = new List<StageTimeline>();
            for (int i = 0; i < count; i++) if (Timeline(file, first + i * Entry) is { } timeline) found.Add(timeline);
            return found;
        }
        catch (ArgumentOutOfRangeException) { return []; }
    }

    private static StageTimeline? Timeline(byte[] b, int entry)
    {
        int name = entry + I32(b, entry + 4), slots = entry + I32(b, entry + 8), slotCount = I32(b, entry + 12), data = entry + I32(b, entry + 20);
        if (Tag(b, data) != "TMLB") return null;
        int end = b.AsSpan(name).IndexOf((byte)0);
        var objects = new Dictionary<int, uint>();
        for (int i = 0; i < slotCount; i++) objects[I32(b, slots + 8 * i)] = (uint)I32(b, slots + 8 * i + 4);
        var actors = new List<(int Slot, int[] Tracks)>();
        var tracks = new Dictionary<int, int[]>();
        var commands = new Dictionary<int, (StageAction Action, int Frame, double Fade)>();
        for (int i = 0, at = data + 12, count = I32(b, data + 8); i < count; i++)
        {
            int length = I32(b, at + 4), id = I16(b, at + 8);
            if (length < 8) return null;
            switch (Tag(b, at))
            {
                case "TMAC": actors.Add((I16(b, at + 10), Ids(b, at + 8 + I32(b, at + 20), I32(b, at + 24)))); break;
                case "TMTR": tracks[id] = Ids(b, at + 8 + I32(b, at + 12), I32(b, at + 16)); break;
                case "C058": commands[id] = (StageAction.Show, I16(b, at + 10), 0); break;
                case "C019": commands[id] = (StageAction.Hide, I16(b, at + 10), 0); break;
                // 1 lets the effect run out; a higher number starts another look of an effect that stays.
                case "C059": commands[id] = (I32(b, at + 20) == 1 ? StageAction.Fade : StageAction.Switch, I16(b, at + 10), 0); break;
                case "C056": commands[id] = (StageAction.Sound, I16(b, at + 10), Seconds(b, at + 20)); break;
                case "C057": commands[id] = (StageAction.Quiet, I16(b, at + 10), Seconds(b, at + 20)); break;
            }
            at += length;
        }
        var list = new List<StageCommand>();
        foreach (var (slot, own) in actors)
            if (objects.TryGetValue(slot, out uint target))
                foreach (int id in own.Where(tracks.ContainsKey).SelectMany(t => tracks[t]))
                    if (commands.TryGetValue(id, out var c)) list.Add(new(target, c.Action, c.Frame, c.Fade));
        return new(Encoding.ASCII.GetString(b, name, end), list);
    }

    // The parts each stage shows. Stages that show the same are one; those that only take away are left out.
    internal static IReadOnlyList<SceneStage> Of(IReadOnlyList<StageTimeline> timelines, IReadOnlyDictionary<uint, ScenePiece> pieces)
    {
        var touched = timelines.SelectMany(t => t.Commands).Select(c => c.Object).Where(pieces.ContainsKey).ToHashSet();
        var always = pieces.Where(p => !touched.Contains(p.Key)).Select(p => new StagePart(p.Value, 0, false)).ToList();
        if (touched.Count == 0) return pieces.Count > 0 ? [new([], always, [])] : [];
        var stages = new List<SceneStage>();
        foreach (var timeline in timelines)
        {
            var own = timeline.Commands.Where(c => pieces.ContainsKey(c.Object)).GroupBy(c => c.Object).ToList();
            var shown = own.Where(g => g.Any(c => c.Action == StageAction.Show)).Select(g => new StagePart(pieces[g.Key],
                Math.Round(g.Where(c => c.Action == StageAction.Show).Min(c => c.Frame) / FramesPerSecond, 2), g.Any(c => c.Action == StageAction.Switch))).ToList();
            if (shown.Count == 0) continue;
            // Still there from the stage before, and going away or changing in this one.
            var before = own.Where(g => g.All(c => c.Action != StageAction.Show) && g.Any(c => c.Action is StageAction.Fade or StageAction.Switch)).Select(g => pieces[g.Key].Path).Distinct().ToList();
            var parts = shown.Concat(always).Distinct().ToList();
            var same = stages.FindIndex(s => s.Parts.ToHashSet().SetEquals(parts) && s.Before.SequenceEqual(before));
            if (same < 0) stages.Add(new([timeline.Name], parts, before));
            else if (!stages[same].Names.Contains(timeline.Name)) stages[same] = stages[same] with { Names = [.. stages[same].Names, timeline.Name] };
        }
        return stages;
    }

    private static double Seconds(byte[] b, int at) => BinaryPrimitives.ReadSingleLittleEndian(b.AsSpan(at, 4)) is >= 0 and <= 60_000 and var ms ? Math.Round(ms / 1000.0, 3) : 0;
    private static int I32(byte[] b, int at) => BinaryPrimitives.ReadInt32LittleEndian(b.AsSpan(at, 4));
    private static int I16(byte[] b, int at) => BinaryPrimitives.ReadInt16LittleEndian(b.AsSpan(at, 2));
    private static string Tag(byte[] b, int at) => Encoding.ASCII.GetString(b.AsSpan(at, 4));
    private static int[] Ids(byte[] b, int at, int count)
    {
        if (count < 0) throw new ArgumentOutOfRangeException(nameof(count));
        var ids = new int[Math.Min(count, b.Length)];
        for (int i = 0; i < ids.Length; i++) ids[i] = I16(b, at + 2 * i);
        return ids;
    }
}
