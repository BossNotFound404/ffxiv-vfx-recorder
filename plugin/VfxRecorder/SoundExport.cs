using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace VfxRecorder;

// What the game's files say, as far as this needs it.
internal interface ISoundSource
{
    byte[]? Data(string path);
    // The animations that play an effect.
    IReadOnlyList<AnimationUse> Animations(string effect);
    // The scenes that an effect is placed in.
    IReadOnlyList<SoundScene> Scenes(string effect);
}

internal sealed record SoundResult(int Files, string Note);

// R8: puts the sounds of an effect next to its exported layers, as 04-audio/<name>_音效1.wav with a list that the
// import script reads. Never touches the layers; a sound that cannot be made costs itself only.
internal static partial class SoundExport
{
    internal const string Folder = "04-audio", List = "音效.json", Schema = "effect-audio/1";
    internal const int MaxSounds = 12;
    private const int MaxChoices = 4;
    private const double Together = 0.02;

    // Choice 0 always plays; from 1 on they are the ways different actions sound, of which one is right.
    // Later: heard when the effect goes away or changes; where that is, only the editor knows.
    // Beside: named by another effect of the same animation, while this one is not silent itself.
    internal sealed record Planned(SoundCue Cue, int Choice, string From, bool Later = false, bool Beside = false);

    internal static (List<Planned> Sounds, string? Note) Plan(IReadOnlyList<string> effects, ISoundSource source)
    {
        var found = new List<Planned>();
        string? note = null;
        void Add(SoundCue cue, int choice, string from, bool later = false)
        {
            // An effect and its animation can name the same sound, as do the parts of a set.
            if (!found.Any(f => f.Cue.File == cue.File && f.Cue.Number == cue.Number && Math.Abs(f.Cue.Start - cue.Start) < Together && f.Later == later && (f.Choice == choice || f.Choice == 0)))
                found.Add(new(cue, choice, from, later));
        }
        foreach (string effect in effects.Distinct())
        {
            byte[] data = source.Data(effect) ?? throw new InvalidDataException("游戏里没有这个特效文件。");
            foreach (var cue in EffectSound.OfEffect(data)) Add(cue, 0, "特效文件");
        }
        if (effects.Count == 1)
        {
            var ways = source.Animations(effects[0]).Where(a => a.Cues.Length > 0)
                .GroupBy(a => string.Join('|', a.Cues.Select(c => FormattableString.Invariant($"{c.File}#{c.Number}@{c.Start:0.000}")))).ToList();
            if (ways.Count > MaxChoices) note = "很多动作都用这个特效，声音各不相同，没法确定是哪一个，没有导出动作里的声音。";
            else
                for (int i = 0; i < ways.Count; i++)
                    foreach (var cue in ways[i].First().Cues) Add(cue, ways.Count == 1 ? 0 : i + 1, "动作 " + ways[i].First().Animation);
            if (ways.Count is > 1 and <= MaxChoices) note = $"有 {ways.Count} 个动作用这个特效，声音不同，都导出了。AE 里默认只开第一种，请听一下再选。";
        }
        if (effects.Count == 1) note = AddBeside(effects[0], source, found, note);
        var scenes = SceneSound.Of(effects, source.Scenes(effects[0]));
        var staged = scenes.Where(w => !w.Later).ToList();
        if (staged.Count > MaxChoices) note = "这个部件在很多阶段里声音各不相同，没法确定是哪一个，没有导出机关的声音。";
        else
        {
            for (int i = 0; i < staged.Count; i++)
                foreach (var cue in staged[i].Cues) Add(cue, staged.Count == 1 ? 0 : i + 1, staged[i].From);
            if (staged.Count > 1) note = $"机关有 {staged.Count} 个阶段用到它，声音不同，都导出了。AE 里默认只开第一种，请听一下再选。";
            var after = scenes.Where(w => w.Later).Take(MaxChoices).ToList();
            foreach (var way in after)
                foreach (var cue in way.Cues) Add(cue, 0, way.From, true);
            if (after.Count > 0) note += "还有它消失或变化时的声音，AE 里默认关闭，请自己放到对应的时间。";
        }
        if (found.Count > MaxSounds) note = $"声音太多，只导出前 {MaxSounds} 个。" + note;
        return (found.OrderBy(f => f.Beside).ThenBy(f => f.Later).ThenBy(f => f.Choice).ThenBy(f => f.Cue.Start).Take(MaxSounds).ToList(), note);
    }

    // An animation often plays several effects of which one carries the sound for all.
    private static string? AddBeside(string effect, ISoundSource source, List<Planned> found, string? note)
    {
        var known = new Dictionary<string, SoundCue[]>();
        SoundCue[] Of(string path)
        {
            if (known.TryGetValue(path, out var cues)) return cues;
            try { return known[path] = source.Data(path) is { } data ? EffectSound.OfEffect(data) : []; }
            catch (InvalidDataException) { return known[path] = []; }
        }
        var ways = source.Animations(effect).Select(a => (a.Animation, Cues: a.Beside.SelectMany(b => Of(b.Path).Select(c => c with { Start = Math.Round(c.Start + b.At, 4) }))
                .DistinctBy(c => (c.File, c.Number, Math.Round(c.Start, 2))).OrderBy(c => c.Start).ToArray())).Where(a => a.Cues.Length > 0)
            .GroupBy(a => string.Join('|', a.Cues.Select(c => FormattableString.Invariant($"{c.File}#{c.Number}@{c.Start:0.00}")))).Select(g => g.First()).ToList();
        if (ways.Count == 0) return note;
        if (ways.Count > MaxChoices) return note ?? (found.Count == 0 ? "很多动作都用这个特效，声音各不相同，没法确定是哪一个，没有导出动作里的声音。" : null);
        bool silent = found.Count == 0 && note == null;
        int before = found.Count;
        for (int i = 0; i < ways.Count; i++)
            foreach (var cue in ways[i].Cues)
                if (silent) found.Add(new(cue, ways.Count == 1 ? 0 : i + 1, "动作 " + ways[i].Animation + " 里的其他特效"));
                else if (!found.Any(f => f.Cue.File == cue.File && f.Cue.Number == cue.Number && Math.Abs(f.Cue.Start - cue.Start) < Together))
                    found.Add(new(cue, 0, "动作 " + ways[i].Animation + " 里的其他特效", Beside: true));
        if (silent) return ways.Count > 1 ? $"有 {ways.Count} 个动作用这个特效，声音不同，都导出了。AE 里默认只开第一种，请听一下再选。" : null;
        return found.Count > before ? note + "同一个动作里其他特效的声音也导出了，AE 里默认关闭。" : note;
    }

    // 0.9: a take was made into a loop that plays for the given time. Sounds that go round in the game as well
    // (those of a place) go on with it; one that is heard once would only pile up. Null: the loop needs none of its own.
    internal static string? ForLoop(string take, string loop, double seconds, Func<string, IReadOnlyList<string>?> partsOf, ISoundSource source, CancellationToken token)
    {
        if (!HasPlaceSounds(take)) return null;
        var (name, effects) = Describe(take, partsOf);
        return Write(loop, name, effects, source, token, seconds).Files > 0 ? "机关持续的声音会跟着循环一直响。" : null;
    }

    // Only these can go round. Told from the take's own list, without the game's files.
    internal static bool HasPlaceSounds(string take)
    {
        if (Files(take) == null) return false;
        using var doc = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(take, Folder, List)));
        return doc.RootElement.GetProperty("sounds").EnumerateArray().Any(s => s.TryGetProperty("from", out var from) && from.GetString()?.StartsWith(SceneSound.Place, StringComparison.Ordinal) == true);
    }

    internal static SoundResult Write(string folder, string name, IReadOnlyList<string> effects, ISoundSource source, CancellationToken token, double? loopSeconds = null)
    {
        var (planned, note) = Plan(effects, source);
        var rows = new List<object>();
        var problems = new List<string>();
        double length = loopSeconds ?? TakeSeconds(folder);
        bool goesOn = false;
        string staged = Path.Combine(folder, $".{Folder}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(staged);
        try
        {
            int first = planned.Where(p => p.Choice > 0).Select(p => p.Choice).DefaultIfEmpty(0).Min();
            foreach (var p in planned)
            {
                token.ThrowIfCancellationRequested();
                try
                {
                    var sound = new SoundFile(source.Data(p.Cue.File) ?? throw new InvalidDataException("游戏里没有这个声音文件。"));
                    var variants = Played(sound, p.Cue, length);
                    bool loops = !p.Later && Lasts(sound, p.Cue);
                    goesOn |= loops;
                    for (int v = 0; v < variants.Length && rows.Count < 2 * MaxSounds; v++)
                    {
                        string file = $"{name}_音效{rows.Count + 1}.wav";
                        File.WriteAllBytes(Path.Combine(staged, file), SoundFile.Wav(variants[v]));
                        rows.Add(new { file, start = Math.Round(p.Cue.Start, 4), seconds = Math.Round(variants[v].Seconds, 3), muted = v > 0 || p.Choice > first || p.Later || p.Beside, later = p.Later, beside = p.Beside, loops,
                            from = p.From, variant = variants.Length > 1 ? v + 1 : 0, source = p.Cue.File, number = p.Cue.Number });
                    }
                }
                catch (InvalidDataException e) { problems.Add($"{Path.GetFileName(p.Cue.File)}：{e.Message}"); }
            }
            if (loopSeconds != null && !goesOn) return new(0, "");
            if (problems.Count > 0) note = $"有 {problems.Count} 个声音没有导出（{string.Join("；", problems.Distinct().Take(3)).TrimEnd('。')}）。" + note;
            if (rows.Count == 0) return new(0, planned.Count == 0 && note == null ? "这个特效自己、它的动作和场地机关里都没有写声音。" : note ?? "");
            File.WriteAllText(Path.Combine(staged, List), JsonSerializer.Serialize(new { schema = Schema, sounds = rows, note }, Json), new UTF8Encoding(false));
            Install(folder, staged);
            return new(rows.Count, $"{rows.Count} 个音效。" + note);
        }
        finally { if (Directory.Exists(staged)) Directory.Delete(staged, true); }
    }

    private static bool Lasts(SoundFile sound, SoundCue cue) => cue is { Placed: true, Stop: null } && sound.Loops(cue.Number);

    // A sound placed in a scene that loops and is not stopped lasts as long as the layers do.
    private static Pcm[] Played(SoundFile sound, SoundCue cue, double length)
    {
        if (!cue.Placed) return sound.Render(cue.Number);
        double wanted = cue.Stop is { } stop ? stop + cue.FadeOut + 0.1 : Math.Max(1, length - cue.Start);
        double until = cue.Stop ?? (Lasts(sound, cue) ? wanted - 0.02 : double.MaxValue);
        return sound.Render(cue.Number, wanted).Select(p => SoundFile.Shape(p, cue.FadeIn, until, cue.FadeOut)).ToArray();
    }

    private static double TakeSeconds(string folder)
    {
        const double unknown = 10;
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(folder, "sequence.json")));
            double seconds = doc.RootElement.GetProperty("timelineSourceIndices").GetArrayLength() / doc.RootElement.GetProperty("outputFps").GetDouble();
            return seconds is > 0 and < 110 ? seconds : unknown;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or KeyNotFoundException or InvalidOperationException) { return unknown; }
    }

    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    // Only a folder that this made is replaced, and only its own files in it.
    private static void Install(string folder, string staged)
    {
        string target = Path.Combine(folder, Folder);
        if (!Directory.Exists(target)) { Directory.Move(staged, target); return; }
        var own = Files(folder) ?? throw new IOException($"目录里已有别的「{Folder}」文件夹，没有覆盖。");
        foreach (string file in Directory.GetFiles(staged))
            if (File.Exists(Path.Combine(target, Path.GetFileName(file))) && Path.GetFileName(file) != List && !own.Contains(Path.GetFileName(file)))
                throw new IOException($"「{Folder}」里已有同名的其他文件，没有覆盖。");
        foreach (string old in own) File.Delete(Path.Combine(target, old));
        foreach (string file in Directory.GetFiles(staged)) File.Move(file, Path.Combine(target, Path.GetFileName(file)), true);
    }

    // The sounds a folder has by its own list; null without a list that this wrote.
    internal static string[]? Files(string folder)
    {
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(folder, Folder, List)));
            if (doc.RootElement.GetProperty("schema").GetString() != Schema) return null;
            var names = doc.RootElement.GetProperty("sounds").EnumerateArray().Select(s => s.GetProperty("file").GetString()!).ToArray();
            return names.All(n => n == Path.GetFileName(n) && n.EndsWith(".wav", StringComparison.Ordinal)) ? names : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or KeyNotFoundException or InvalidOperationException) { return null; }
    }

    // A take made before: what was played, and what its files are called.
    internal static (string Name, string[] Effects) Describe(string folder, Func<string, IReadOnlyList<string>?> partsOf)
    {
        using var doc = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(folder, "sequence.json")));
        var root = doc.RootElement;
        string? path = root.TryGetProperty("label", out var label) && label.ValueKind == JsonValueKind.Object && label.TryGetProperty("preset", out var preset) &&
            preset.ValueKind == JsonValueKind.Object ? preset.GetProperty("path").GetString() : null;
        string shot = Path.Combine(folder, "拍摄记录.json");
        if (path == null && File.Exists(shot))
        {
            using var record = JsonDocument.Parse(File.ReadAllBytes(shot));
            path = record.RootElement.GetProperty("effect").GetProperty("path").GetString();
        }
        if (string.IsNullOrEmpty(path)) throw new InvalidDataException("素材里没有记下是哪个特效。");
        string name = root.TryGetProperty("mediaName", out var media) && media.GetString() is { Length: > 0 } named ? named : Path.GetFileName(folder);
        if (!path.StartsWith(PresetLibrary.SetFolder, StringComparison.Ordinal)) return (name, [path]);
        return (name, partsOf(path)?.ToArray() ?? throw new InvalidDataException("这套特效的部件不在预设库里了。"));
    }

    // Import scripts made before R8 do not know the sounds. Their settings go into the present script.
    internal static bool UpdateImporter(string folder, string importer, string template)
    {
        string file = Path.Combine(folder, importer);
        if (!File.Exists(file)) return false;
        string old = File.ReadAllText(file);
        if (old.Contains(Folder, StringComparison.Ordinal)) return true;
        if (Settings().Match(old) is not { Success: true } match) return false;
        try { using var _ = JsonDocument.Parse(match.Groups[1].Value); }
        catch (JsonException) { return false; }
        const string slot = "/*__CAPTURE_CONFIG__*/ null";
        if (!template.Contains(slot, StringComparison.Ordinal)) return false;
        string temp = file + ".tmp";
        File.WriteAllText(temp, template.Replace(slot, match.Groups[1].Value), new UTF8Encoding(true));
        File.Move(temp, file, true);
        return true;
    }

    [GeneratedRegex(@"^    var cfg = (\{.*\});\r?$", RegexOptions.Multiline)]
    private static partial Regex Settings();
}
