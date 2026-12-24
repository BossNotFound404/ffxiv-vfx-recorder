using System.Buffers.Binary;
using System.Text;

namespace VfxRecorder;

// R8: the sounds that go with an effect, read from the game's files. Nothing here needs the game.
// Where a sound is named: an emitter of the effect itself (.avfx), or the animation that plays the effect (.tmb).
internal sealed record SoundCue(string File, int Number, double Start)             // seconds from the effect's start
{
    // Of a sound placed in a scene: it goes on until it is stopped, these seconds after its own start.
    internal bool Placed { get; init; }
    internal double FadeIn { get; init; }
    internal double FadeOut { get; init; }
    internal double? Stop { get; init; }
}
// One way an effect is played: the animation, its own sounds, and the effects it plays next to this one, all told from this one's start.
internal sealed record AnimationUse(string Animation, SoundCue[] Cues, (string Path, double At)[] Beside);
internal sealed record PlayedEffect(string Path, double At, SoundCue[] Cues);    // cues: seconds from the effect's start

internal static class EffectSound
{
    // Effects count 60 frames a second, animations 30 (checked against recorded effects and the animations' own seconds).
    private const double EffectRate = 60, AnimationRate = 30;
    private const int MaxDepth = 8, MaxCues = 64;

    private static int I32(byte[] b, int at) => BinaryPrimitives.ReadInt32LittleEndian(b.AsSpan(at, 4));

    private readonly record struct Block(string Name, int At, int Length);

    private static List<Block> Blocks(byte[] b, int at, int end)
    {
        var found = new List<Block>();
        while (at + 8 <= end)
        {
            int length = I32(b, at + 4);
            if (length < 0 || length > end - at - 8) break;
            // Names are stored backwards and filled up with zeros.
            found.Add(new(new string(Encoding.ASCII.GetString(b, at, 4).Reverse().ToArray()).Trim('\0'), at + 8, length));
            at += 8 + ((length + 3) & ~3);
        }
        return found;
    }

    private static List<Block> Inside(byte[] b, Block block) => Blocks(b, block.At, block.At + block.Length);

    private static int Value(byte[] b, List<Block> fields, string name, int missing)
    {
        foreach (var f in fields)
            if (f.Name == name) return f.Length >= 4 ? I32(b, f.At) : f.Length > 0 ? b[f.At] : missing;
        return missing;
    }

    // Every item block repeats the ones before it: the last holds them all. A new item begins with its first field.
    private static List<List<Block>> Items(byte[] b, List<Block> owner, string name, string first)
    {
        var items = new List<List<Block>>();
        int last = owner.FindLastIndex(x => x.Name == name);
        if (last < 0) return items;
        foreach (var field in Inside(b, owner[last]))
        {
            if (field.Name == first) items.Add([]);
            if (items.Count > 0) items[^1].Add(field);
        }
        return items;
    }

    // Scheduler -> timeline -> emitter -> emitters it makes, adding up when each one starts.
    internal static SoundCue[] OfEffect(byte[] b)
    {
        var root = Blocks(b, 0, b.Length);
        if (root.Count == 0) throw new InvalidDataException("特效文件的内容和预期不一样。");
        var top = root.Count == 1 ? Inside(b, root[0]) : root;
        List<List<Block>> All(string name) => top.Where(x => x.Name == name).Select(x => Inside(b, x)).ToList();
        List<List<Block>> emitters = All("Emit"), timelines = All("TmLn");
        var cues = new List<SoundCue>();

        void Emit(int number, int frame, int depth)
        {
            if (number < 0 || number >= emitters.Count || depth > MaxDepth || cues.Count >= MaxCues) return;
            var emitter = emitters[number];
            int named = emitter.FindIndex(x => x.Name == "SdNm");
            if (named >= 0 && Name(b, emitter[named].At, emitter[named].Length) is { } file)
                cues.Add(new(file, Value(b, emitter, "SdNo", 0), frame / EffectRate));
            // The list of made emitters begins with the made particles.
            int particles = Items(b, emitter, "ItPr", "bEnb").Count;
            foreach (var item in Items(b, emitter, "ItEm", "bEnb").Skip(particles))
                if (Value(b, item, "bEnb", 1) != 0)
                    Emit(Value(b, item, "TgtB", -1), frame + Math.Max(0, Value(b, item, "CrTm", 1) - 1) + Math.Max(0, Value(b, item, "GenD", 0)), depth + 1);
        }

        // What starts by itself; the other scheduler entries, the triggers, wait for the game to call them.
        foreach (var scheduler in All("Schd"))
            foreach (var entry in Items(b, scheduler, "Item", "bEna"))
                if (Value(b, entry, "bEna", 0) != 0 && Value(b, entry, "TlNo", -1) is >= 0 and var line && line < timelines.Count)
                    foreach (var item in Items(b, timelines[line], "Item", "bEna"))
                        if (Value(b, item, "bEna", 0) != 0)
                            Emit(Value(b, item, "EmNo", -1), Math.Max(0, Value(b, entry, "StTm", 0)) + Math.Max(0, Value(b, item, "StTm", 0)), 0);
        return cues.Distinct().OrderBy(c => c.Start).ToArray();
    }

    // A sound file's name out of the game's files; anything else is not one.
    private static string? Name(byte[] b, int at, int longest)
    {
        if (at < 0 || at >= b.Length) return null;
        int end = Array.IndexOf(b, (byte)0, at, Math.Min(longest, b.Length - at));
        string name = Encoding.ASCII.GetString(b, at, (end < 0 ? Math.Min(longest, b.Length - at) : end - at)).ToLowerInvariant();
        return name.EndsWith(".scd", StringComparison.Ordinal) && name.Length > 5 ? name : null;
    }

    // Every effect an animation plays, with the sounds the animation itself plays, as seen from that effect.
    internal static PlayedEffect[] OfAnimation(byte[] b)
    {
        if (b.Length < 12 || Encoding.ASCII.GetString(b, 0, 4) != "TMLB") return [];
        var effects = new List<(string Path, double At)>();
        var sounds = new List<SoundCue>();
        int entries = I32(b, 8), at = 12;
        for (int i = 0; i < entries && at + 12 <= b.Length; i++)
        {
            int length = I32(b, at + 4);
            if (length < 8 || length > b.Length - at) break;
            string tag = Encoding.ASCII.GetString(b, at, 4);
            double time = BinaryPrimitives.ReadInt16LittleEndian(b.AsSpan(at + 10, 2)) / AnimationRate;
            if (tag == "C063" && length >= 28)
            {
                if (Text(b, at + 8L + I32(b, at + 20)) is { } file && file.EndsWith(".scd", StringComparison.Ordinal))
                    sounds.Add(new(file, I32(b, at + 24), time));
            }
            else if (tag is "C012" or "C173" && length >= 24 && Text(b, at + 8L + I32(b, at + 20)) is { } path && path.EndsWith(".avfx", StringComparison.Ordinal))
                effects.Add((path, time));
            at += length;
        }
        return effects.Distinct().Select(e => new PlayedEffect(e.Path, e.At,
            sounds.Select(s => s with { Start = Math.Round(s.Start - e.At, 4) }).Distinct().OrderBy(s => s.Start).ToArray())).ToArray();
    }

    private static string? Text(byte[] b, long at)
    {
        if (at < 12 || at >= b.Length) return null;
        int end = Array.IndexOf(b, (byte)0, (int)at, (int)Math.Min(200, b.Length - at));
        return end <= at ? null : Encoding.ASCII.GetString(b, (int)at, end - (int)at).ToLowerInvariant();
    }
}
