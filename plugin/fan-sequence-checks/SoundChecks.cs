using System.Buffers.Binary;
using System.Text;
using System.Text.Json;
using ReplayList;
using VfxRecorder;

// R8: made-up effects, animations and sound files; no game is needed.
internal static class SoundChecks
{
    private static void Check(bool ok, string what) { if (!ok) throw new Exception("Sound check failed: " + what); }

    private static byte[] Join(params byte[][] parts) => parts.SelectMany(p => p).ToArray();
    private static byte[] Int(int v) { var b = new byte[4]; BinaryPrimitives.WriteInt32LittleEndian(b, v); return b; }
    private static byte[] Short(int v) => Int(v)[..2];
    private static byte[] Float(float v) => BitConverter.GetBytes(v);
    private static byte[] Block(string tag, params byte[][] parts)
    {
        byte[] body = Join(parts), name = tag.PadLeft(4, '\0').Reverse().Select(c => (byte)c).ToArray();
        return Join(name, Int(body.Length), body, new byte[-body.Length & 3]);
    }
    private static byte[] Field(string tag, int value) => Block(tag, Int(value));
    private static byte[] Text(string tag, string value) => Block(tag, Encoding.ASCII.GetBytes(value + "\0"));

    private static byte[] Effect()
    {
        byte[] Line(int emitter, int start, int on = 1) => Join(Field("bEna", on), Field("StTm", start), Field("EdTm", 90), Field("EmNo", emitter));
        byte[] Made(int target, int time) => Join(Field("bEnb", 1), Field("TgtB", target), Field("CrTm", time));
        return Block("AVFX",
            Block("Schd", Field("ItCn", 1), Field("TrCn", 1), Block("Item", Field("bEna", 1), Field("StTm", 6), Field("TlNo", 0)),
                Block("Trgr", Field("bEna", 1), Field("StTm", 0), Field("TlNo", 1))),
            Block("TmLn", Block("Item", Line(0, 0)), Block("Item", Line(0, 0), Line(2, 24), Line(3, 0, 0))),
            Block("TmLn", Block("Item", Line(3, 0))),
            Block("Emit", Text("SdNm", "sound/vfx/A.scd"), Field("SdNo", 2), Block("ItPr", Made(0, 1)), Block("ItEm", Made(0, 1), Made(1, 31))),
            Block("Emit", Text("SdNm", "sound/vfx/b.scd"), Block("ItEm", Made(1, 1))),   // makes itself: must end
            Block("Emit", Text("SdNm", "")),
            Block("Emit", Text("SdNm", "sound/vfx/never.scd")));
    }

    // Entries first, their texts after them; offsets count from behind the tag and size.
    private static byte[] Animation(params (string Tag, int Time, string Path, int Number)[] rows)
    {
        const int size = 40;
        var texts = new List<byte>();
        var entries = new List<byte>();
        for (int i = 0; i < rows.Length; i++)
        {
            int at = 12 + size * i, text = 12 + size * rows.Length + texts.Count;
            byte[] entry = Join(Encoding.ASCII.GetBytes(rows[i].Tag), Int(size), Short(i), Short(rows[i].Time), Int(1), Int(0), Int(text - at - 8), Int(rows[i].Number));
            entries.AddRange(Join(entry, new byte[size - entry.Length]));
            texts.AddRange(Encoding.ASCII.GetBytes(rows[i].Path + "\0"));
        }
        return Join("TMLB"u8.ToArray(), Int(12 + entries.Count + texts.Count), Int(rows.Length), entries.ToArray(), texts.ToArray());
    }

    private const int SourceRate = 24000, Blocks = 40, BlockSize = 70, PerBlock = 128;

    // A level tone needs no encoder: each block holds it, and pair 1 (512, -256) with nothing added keeps it.
    private static byte[] Audio(short level, int loopFrom = 0, int loopTo = 0)
    {
        byte[] block = Join([1], Short(16), Short(level), Short(level), new byte[BlockSize - 7]);
        byte[] wave = Join(Short(2), Short(1), Int(SourceRate), Int(SourceRate * BlockSize / PerBlock), Short(BlockSize), Short(4), Short(32), Short(PerBlock), Short(7),
            Join(new[] { 256, 0, 512, -256, 0, 0, 192, 64, 240, 0, 460, -208, 392, -232 }.Select(Short).ToArray()));
        return Join(Int(BlockSize * Blocks), Int(1), Int(SourceRate), Int(12), Int(loopFrom), Int(loopTo), Int(wave.Length), Int(0), wave, Join(Enumerable.Repeat(block, Blocks).ToArray()));
    }

    private static byte[] Sound(int type, float volume, params (byte[] Track, byte[] Audio)[] parts) => Sound(0, type, volume, parts);
    private static byte[] Sound(int flags, int type, float volume, (byte[] Track, byte[] Audio)[] parts)
    {
        byte[] entry = Join([(byte)parts.Length, 0, 0, (byte)type], Int(flags), Float(volume), Int(0),
            Join(parts.Select((_, i) => Join(Short(i), Short(i), type == 2 ? Int(1) : [])).ToArray()));
        const int head = 0x30;
        int tables = head + 0x20, tracks = tables + 4, audios = tracks + 4 * parts.Length, at = audios + 4 * parts.Length;
        var offsets = new List<byte[]>();
        var bodies = new List<byte[]>();
        foreach (var body in new[] { entry }.Concat(parts.Select(p => p.Track)).Concat(parts.Select(p => p.Audio)))
        {
            offsets.Add(Int(at));
            bodies.Add(body);
            at += body.Length;
        }
        byte[] first = Join("SEDBSSCF"u8.ToArray(), Int(3), Short(0x400), Short(head));
        return Join(first, new byte[head - first.Length], Short(1), Short(parts.Length), Short(parts.Length), Short(0), Int(tracks), Int(audios), new byte[16],
            Join(offsets.ToArray()), Join(bodies.ToArray()), new byte[16]);
    }

    private static byte[] Track(params byte[][] commands) => Join(Short(47), Short(11), Short(5), Int(0), Join(commands), Short(7), Short(0));
    private static byte[] Volume(float value, int over) => Join(Short(1), Float(value), Int(over));

    private sealed class Files : ISoundSource
    {
        internal readonly Dictionary<string, byte[]> All = [];
        internal readonly List<AnimationUse> Uses = [];
        internal readonly List<SoundScene> Places = [];
        public IReadOnlyList<SoundScene> Scenes(string effect) => Places;
        public byte[]? Data(string path) => All.GetValueOrDefault(path);
        public IReadOnlyList<AnimationUse> Animations(string effect) => Uses;
    }

    internal static void Run(string directory)
    {
        // The effect's own sounds: the scheduler's 6 frames, then 30 more until the second emitter is made.
        var own = EffectSound.OfEffect(Effect());
        Check(own.SequenceEqual([new SoundCue("sound/vfx/a.scd", 2, 0.1), .. own.Skip(1)]) && own[1] == new SoundCue("sound/vfx/b.scd", 0, 0.6) &&
            own.All(c => c.File != "sound/vfx/never.scd"), "sounds of an effect");

        // Animations count 30 frames a second, and their times are told from the effect's start.
        var played = EffectSound.OfAnimation(Animation(("C012", 15, "vfx/x.avfx", 0), ("C063", 15, "sound/Hit.scd", 1), ("C063", 45, "sound/late.scd", 0), ("C173", 30, "vfx/y.avfx", 0), ("C010", 0, "cbbm_sp01", 0)));
        Check(played.Length == 2 && played[0].Path == "vfx/x.avfx" && played[0].At == 0.5 && played[0].Cues.SequenceEqual([new("sound/hit.scd", 1, 0), new("sound/late.scd", 0, 1)]) &&
            played[1].Cues[0].Start == -0.5, "sounds of an animation");
        Check(EffectSound.OfAnimation([1, 2, 3]).Length == 0, "not an animation");

        // Volume, pitch, waiting and mixing.
        double length = Blocks * PerBlock / (double)SourceRate;
        short level = 8192;
        Pcm One(byte[] track, float volume = 1) => new SoundFile(Sound(1, volume, (track, Audio(level)))).Render(0).Single();
        static double Mid(Pcm p, double at) => p.Samples[(int)(at * p.Rate) * p.Channels];
        var plain = One(Track(), 0.5f);
        Check(plain.Rate == 48000 && Math.Abs(plain.Seconds - length) < 0.001 && Math.Abs(Mid(plain, length / 2) - 0.125) < 0.0005, "a plain sound");
        var late = One(Track(Join(Short(3), Int(200))));
        Check(Math.Abs(late.Seconds - length - 0.2) < 0.001 && Mid(late, 0.15) == 0 && Math.Abs(Mid(late, 0.3) - 0.25) < 0.0005, "a sound that waits");
        var rising = One(Track(Volume(0, 0), Volume(1, 100)));
        Check(Math.Abs(Mid(rising, 0.05) - 0.125) < 0.002 && Math.Abs(Mid(rising, 0.15) - 0.25) < 0.0005, "a sound that rises");
        var high = One(Track(Join(Short(2), Float(2), Int(0))));
        Check(Math.Abs(high.Seconds - length / 2) < 0.001, "a higher sound is shorter");
        var pair = Sound(1, 1, (Track(), Audio(level)), (Track(), Audio(level)));
        Check(Math.Abs(Mid(new SoundFile(pair).Render(0).Single(), length / 2) - 0.5) < 0.001, "two at once");
        Check(new SoundFile(Sound(2, 1, (Track(), Audio(level)), (Track(), Audio(level)))).Render(0).Length == 2, "one of two");
        byte[] wav = SoundFile.Wav(new(48000, 2, [2, -2, 1, 0]));
        Check(wav.Length == 52 && BitConverter.ToInt16(wav, 44) is > 32700 and var top && BitConverter.ToInt16(wav, 46) == -top && BitConverter.ToInt16(wav, 22) == 2, "wav is not clipped");

        // Damaged files are refused, never worse.
        var random = new Random(8);
        foreach (byte[] good in new[] { pair, Effect(), Animation(("C012", 0, "vfx/x.avfx", 0), ("C063", 0, "sound/a.scd", 0)) })
            for (int i = 0; i < 1500; i++)
            {
                byte[] bad = i % 3 == 0 ? good[..random.Next(good.Length)] : (byte[])good.Clone();
                for (int k = 0; k < 4 && bad.Length > 0; k++) bad[random.Next(Math.Min(bad.Length, i % 2 == 0 ? 400 : bad.Length))] = (byte)random.Next(256);
                try { if (ReferenceEquals(good, pair)) new SoundFile(bad).Render(0); else { EffectSound.OfAnimation(bad); EffectSound.OfEffect(bad); } }
                catch (InvalidDataException) { }
            }

        // What goes into the folder.
        var files = new Files();
        files.All["vfx/x.avfx"] = Effect();
        files.All["sound/vfx/a.scd"] = files.All["sound/vfx/b.scd"] = files.All["sound/one.scd"] = files.All["sound/two.scd"] = Sound(1, 1, (Track(), Audio(level)));
        files.Uses.Add(new("sp01", [new("sound/one.scd", 0, 0.1), new("sound/vfx/b.scd", 0, 0.605)], []));
        files.Uses.Add(new("sp02", [new("sound/one.scd", 0, 0.1), new("sound/vfx/b.scd", 0, 0.605)], []));
        var (plan, note) = SoundExport.Plan(["vfx/x.avfx"], files);
        Check(plan.Count == 3 && note == null && plan.All(p => p.Choice == 0), "the same sound is taken once");
        files.Uses.Add(new("sp03", [new("sound/two.scd", 0, 0)], []));
        (plan, note) = SoundExport.Plan(["vfx/x.avfx"], files);
        Check(plan.Count(p => p.Choice == 1) == 1 && plan.Count(p => p.Choice == 2) == 1 && note!.Contains("2 个动作"), "actions that sound different");
        string take = Directory.CreateDirectory(Path.Combine(directory, "sound-take")).FullName;
        var result = SoundExport.Write(take, "水箭头_1", ["vfx/x.avfx"], files, default);   // sound 2 of a.scd does not exist
        string[] names = SoundExport.Files(take)!;
        Check(result.Files == 3 && result.Note.Contains("1 个声音没有导出") && names[0] == "水箭头_1_音效1.wav" && names.All(n => File.Exists(Path.Combine(take, "04-audio", n))), "sounds next to the layers");
        using (var list = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(take, "04-audio", "音效.json"))))
            Check(list.RootElement.GetProperty("sounds").EnumerateArray().Select(s => s.GetProperty("muted").GetBoolean()).SequenceEqual([false, false, true]), "one choice is on");
        // Again, with fewer sounds: its own old files go, the user's stay.
        File.WriteAllText(Path.Combine(take, "04-audio", "我的.wav"), "mine");
        files.Uses.Clear();
        Check(SoundExport.Write(take, "水箭头_1", ["vfx/x.avfx"], files, default).Files == 1 && Directory.GetFiles(Path.Combine(take, "04-audio")).Length == 3, "made again");
        string other = Directory.CreateDirectory(Path.Combine(directory, "sound-other", "04-audio")).Parent!.FullName;
        try { SoundExport.Write(other, "x", ["vfx/x.avfx"], files, default); Check(false, "a folder of the user's"); } catch (IOException) { }
        Check(Directory.GetFileSystemEntries(other).Length == 1, "nothing left behind");
        files.All["vfx/none.avfx"] = Block("AVFX", Field("Ver", 1), Field("x", 2));
        string silent = Directory.CreateDirectory(Path.Combine(directory, "sound-silent")).FullName;
        Check(SoundExport.Write(silent, "x", ["vfx/none.avfx"], files, default) is { Files: 0, Note.Length: > 0 } && Directory.GetFileSystemEntries(silent).Length == 0, "an effect without sounds");
        for (int i = 0; i < 6; i++) files.Uses.Add(new($"many{i}", [new("sound/one.scd", i, 0)], []));
        Check(SoundExport.Plan(["vfx/none.avfx"], files) is { Sounds.Count: 0, Note.Length: > 0 }, "too many actions");

        // Another effect of the animation carries the sound: on for an effect without any, else only offered.
        files.Uses.Clear();
        files.Uses.Add(new("sp04", [], [("vfx/x.avfx", 0.5), ("vfx/gone.avfx", 0)]));
        (plan, note) = SoundExport.Plan(["vfx/none.avfx"], files);
        Check(note == null && plan.Select(p => (p.Cue.File, p.Cue.Start, p.Beside)).SequenceEqual([("sound/vfx/a.scd", 0.6, false), ("sound/vfx/b.scd", 1.1, false)]), "the sound of an effect beside it");
        files.Uses[0] = new("sp04", [new("sound/one.scd", 0, 0)], [("vfx/x.avfx", 0.5)]);
        (plan, note) = SoundExport.Plan(["vfx/none.avfx"], files);
        Check(plan.Select(p => p.Beside).SequenceEqual([false, true, true]) && note!.Contains("默认关闭"), "more sounds beside its own");

        // Scenes: 1 and 2 come together, 3 replaces them; sound 11 goes round, 14 is in no stage.
        static StageCommand C(uint id, StageAction action, int frame = 0, double fade = 0) => new(id, action, frame, fade);
        var (show, off, go, on, quiet) = (StageAction.Show, StageAction.Hide, StageAction.Fade, StageAction.Sound, StageAction.Quiet);
        var scene = new SoundScene("b1", new Dictionary<uint, string> { [1] = "bg/a.avfx", [2] = "bg/b.avfx", [3] = "bg/c.avfx" },
            new Dictionary<uint, string> { [10] = "sound/Pop.scd", [11] = "sound/loop.scd", [12] = "sound/end.scd" },
            [new("on", [C(1, show), C(2, show), C(11, on, 0, 1.2), C(10, quiet)]), new("on_a", [C(1, show, 30), C(2, show, 30), C(10, on), C(10, quiet, 60, 0.5), C(11, on, 30)]),
             new("away", [C(1, go), C(2, go), C(3, show), C(12, on), C(11, quiet, 0, 1)]), new("off", [C(1, off), C(2, off), C(3, off), C(10, quiet)])]);
        var way = SceneSound.Of(["bg/A.avfx", "bg/b.avfx"], [scene, scene]);
        Check(way.Count == 2 && !way[0].Later && way[0].From == "机关 b1 的阶段 on_a" && way[0].Cues is [{ File: "sound/pop.scd", Start: -1, Stop: 2, FadeOut: 0.5 }, { File: "sound/loop.scd", Start: 0, Stop: null }] &&
            way[1] is { Later: true, Cues: [{ File: "sound/end.scd" }] }, "stages of a scene");
        Check(SceneSound.Of(["bg/c.avfx"], [scene]) is [{ Later: false, Cues: [{ File: "sound/end.scd" }] }] && SceneSound.Of(["bg/a.avfx", "bg/c.avfx"], [scene]).Count == 0 &&
            SceneSound.Of(["bg/a.avfx", "bg/none.avfx"], [scene]).Count == 0, "only stages that show it");
        Check(SceneSound.Of(["bg/c.avfx"], [new("b2", new Dictionary<uint, string> { [3] = "bg/c.avfx" }, new Dictionary<uint, string> { [14] = "sound/loop.scd" }, [])]) is [{ Cues: [{ Placed: true, Stop: null, Start: 0 }] }], "a scene without stages");

        // A loop lasts as long as the take, from its own points; one that is stopped ends there.
        int whole = Blocks * PerBlock;
        var round = new SoundFile(Sound(1, 1, 1, [(Track(), Audio(level, whole / 2, whole - 1))]));
        Check(round.Loops(0) && Math.Abs(round.Render(0, 1.5).Single().Seconds - 1.5) < 0.001 && Math.Abs(round.Render(0).Single().Seconds - length) < 0.001 &&
            Math.Abs(Mid(round.Render(0, 1.5).Single(), 1.2) - 0.25) < 0.0005, "a sound that loops");
        var shaped = SoundFile.Shape(new(1000, 1, Enumerable.Repeat(1f, 2000).ToArray()), 0.1, 1, 0.5);
        Check(shaped.Samples.Length == 1500 && Math.Abs(shaped.Samples[50] - 0.5) < 0.001 && shaped.Samples[900] == 1 && Math.Abs(shaped.Samples[1250] - 0.5) < 0.001, "fades");
        files.All["bg/a.avfx"] = files.All["vfx/none.avfx"];
        files.All["sound/pop.scd"] = files.All["sound/end.scd"] = files.All["sound/one.scd"];
        files.All["sound/loop.scd"] = Sound(1, 1, 1, [(Track(), Audio(level, 0, whole - 1))]);
        files.Uses.Clear();
        files.Places.Add(scene);
        string placed = Directory.CreateDirectory(Path.Combine(directory, "sound-scene")).FullName;
        File.WriteAllText(Path.Combine(placed, "sequence.json"), "{\"outputFps\":60,\"timelineSourceIndices\":[" + string.Join(',', Enumerable.Repeat(0, 180)) + "]}");
        Check(SoundExport.Write(placed, "机关", ["bg/a.avfx"], files, default) is { Files: 3 } made && made.Note.Contains("消失或变化"), "sounds of a scene");
        using (var list = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(placed, "04-audio", "音效.json"))))
        {
            var rows = list.RootElement.GetProperty("sounds").EnumerateArray().ToArray();
            Check(rows.Select(r => r.GetProperty("muted").GetBoolean()).SequenceEqual([false, false, true]) && rows[2].GetProperty("later").GetBoolean() && rows[0].GetProperty("start").GetDouble() == -1 &&
                Math.Abs(rows[1].GetProperty("seconds").GetDouble() - 3) < 0.01, "a loop as long as the take");
        }
        // Made into a loop, the sound that goes round goes on; the others are there once, as in the take.
        File.WriteAllText(Path.Combine(placed, "sequence.json"), File.ReadAllText(Path.Combine(placed, "sequence.json")).TrimEnd('}') + ",\"mediaName\":\"机关\",\"label\":{\"preset\":{\"path\":\"bg/a.avfx\"}}}");
        string looped = Directory.CreateDirectory(Path.Combine(placed, "05-循环_1.0秒")).FullName;
        Check(SoundExport.ForLoop(placed, looped, 20, _ => null, files, default)!.Contains("跟着循环"), "a sound for a loop");
        using (var list = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(looped, "04-audio", "音效.json"))))
        {
            var rows = list.RootElement.GetProperty("sounds").EnumerateArray().ToArray();
            Check(rows.Select(r => r.GetProperty("loops").GetBoolean()).SequenceEqual([false, true, false]) && Math.Abs(rows[1].GetProperty("seconds").GetDouble() - 20) < 0.01 &&
                rows[0].GetProperty("seconds").GetDouble() < 5 && rows.All(r => File.Exists(Path.Combine(looped, "04-audio", r.GetProperty("file").GetString()!))), "goes on with the loop");
        }
        files.All["sound/loop.scd"] = files.All["sound/one.scd"];   // one that does not go round
        string plainLoop = Directory.CreateDirectory(Path.Combine(placed, "05-循环_2.0秒")).FullName;
        Check(SoundExport.ForLoop(placed, plainLoop, 20, _ => null, files, default) == null && Directory.GetFileSystemEntries(plainLoop).Length == 0, "nothing that goes round");
        Check(!SoundExport.HasPlaceSounds(take) && SoundExport.HasPlaceSounds(placed) &&
            SoundExport.ForLoop(take, plainLoop, 20, _ => throw new InvalidOperationException(), files, default) == null, "a take without sounds of a scene is not looked at");
        Directory.Delete(Path.Combine(placed, "04-audio"), true);
        Check(!SoundExport.HasPlaceSounds(placed) && SoundExport.ForLoop(placed, plainLoop, 20, _ => null, files, default) == null, "a take without sounds stays so");
        files.Places.Clear();

        // Takes made before.
        File.WriteAllText(Path.Combine(take, "sequence.json"), """{"mediaName":"水箭头_1","label":{"preset":{"path":"vfx/x.avfx"}}}""");
        Check(SoundExport.Describe(take, _ => null) is ("水箭头_1", ["vfx/x.avfx"]), "what a take shows");
        File.WriteAllText(Path.Combine(take, "sequence.json"), """{"label":null}""");
        File.WriteAllText(Path.Combine(take, "拍摄记录.json"), """{"effect":{"path":"vfx/scene_set/a/b.avfx"}}""");
        Check(SoundExport.Describe(take, p => p == "vfx/scene_set/a/b.avfx" ? ["1", "2"] : null) is ("sound-take", ["1", "2"]), "a set");
        string script = Path.Combine(take, "i.jsx"), template = "(function () {\r\n    var cfg = /*__CAPTURE_CONFIG__*/ null;\n    // 04-audio\n})();";
        File.WriteAllText(script, "(function () {\n    var cfg = {\"name\": \"水; {1}\"};\n    old();\n})();", new UTF8Encoding(true));
        Check(SoundExport.UpdateImporter(take, "i.jsx", template) && File.ReadAllText(script).Contains("var cfg = {\"name\": \"水; {1}\"};") && !File.ReadAllText(script).Contains("old"), "an older script");
        File.WriteAllText(script, "changed by hand");
        Check(!SoundExport.UpdateImporter(take, "i.jsx", template) && File.ReadAllText(script) == "changed by hand", "a script it does not know");
        Console.WriteLine("Sound checks passed.");
    }
}
