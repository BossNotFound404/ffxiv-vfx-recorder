using System.Text.Json.Nodes;
using VfxRecorder;

// S10: a stand-in with the shape of VFXEditor's public spawn controls (VfxEditor.Spawn.VfxSpawn).
namespace VfxEditor.Spawn
{
    public enum SpawnType { None, Ground, Self, Target }

    public class VfxSpawnItem(string path, SpawnType type)
    {
        public readonly string Path = path;
        public readonly SpawnType Type = type;
    }

    public static class VfxSpawn
    {
        public static readonly Dictionary<nint, (object Vfx, VfxSpawnItem Item)> Vfxs = [];
        public static readonly List<object> ToLoop = [];
        public static bool HasTarget = true;
        private static nint next = 1;
        public static bool IsActive => Vfxs.Count > 0 || ToLoop.Count > 0;
        public static void OnGround(string path, bool canLoop) => Vfxs[next++] = (new object(), new VfxSpawnItem(path, SpawnType.Ground));
        public static void OnSelf(string path, bool canLoop) => Vfxs[next++] = (new object(), new VfxSpawnItem(path, SpawnType.Self));
        public static void OnTarget(string path, bool canLoop)
        {
            if (HasTarget) Vfxs[next++] = (new object(), new VfxSpawnItem(path, SpawnType.Target));
        }
        public static void Clear() { Vfxs.Clear(); ToLoop.Clear(); }
    }

    // The same controls as VFXEditor 1.9.4.6 stores them: the effect is the key, the item the value.
    public class Effect
    {
        public int Removed;
        public void Remove() => Removed++;
    }

    public static class VfxSpawn1946
    {
        public static readonly Dictionary<object, VfxSpawnItem> Vfxs = [];
        public static bool IsActive => Vfxs.Count > 0;
        public static void OnGround(string path, bool canLoop) => Vfxs[new Effect()] = new VfxSpawnItem(path, SpawnType.Ground);
        public static void OnSelf(string path, bool canLoop) => Vfxs[new Effect()] = new VfxSpawnItem(path, SpawnType.Self);
        public static void OnTarget(string path, bool canLoop) => Vfxs[new Effect()] = new VfxSpawnItem(path, SpawnType.Target);
        public static void Clear() => Vfxs.Clear();
    }

    public static class VfxSpawnUnknown
    {
        public static readonly Dictionary<object, string> Vfxs = [];
        public static bool IsActive => false;
        public static void OnGround(string path, bool canLoop) { }
        public static void OnSelf(string path, bool canLoop) { }
        public static void OnTarget(string path, bool canLoop) { }
        public static void Clear() { }
    }
}

internal static class PlaybackChecks
{
    internal static void Run(string directory)
    {
        // Where an effect belongs: read from its binders, by path only when it cannot be read.
        static byte[] Chunk(string tag, params byte[][] parts)
        {
            byte[] body = parts.SelectMany(p => p).ToArray(), name = tag.PadLeft(4, '\0').Reverse().Select(c => (byte)c).ToArray();
            return [.. name, .. BitConverter.GetBytes(body.Length), .. body, .. new byte[(4 - body.Length % 4) % 4]];
        }
        byte[] kind(int value) => Chunk("BnVr", BitConverter.GetBytes(value));
        var start = Chunk("PrpS", Chunk("BPT", new byte[4]));
        Require(SpawnAdvice.FromEffect(Chunk("AVFX", Chunk("Ver", new byte[4]), Chunk("Tex", new byte[5]))).Spawn == PresetSpawn.Ground,
            "没有挂点的特效应推荐脚下。");
        Require(SpawnAdvice.FromEffect(Chunk("AVFX", Chunk("Bind", kind(0), start))) is { Spawn: PresetSpawn.Self, TwoEnds: false },
            "有挂点的特效应推荐自身。");
        Require(SpawnAdvice.FromEffect(Chunk("AVFX", Chunk("Bind", kind(1), start, Chunk("PrpG", new byte[4])))) is { Spawn: PresetSpawn.Link, TwoEnds: true },
            "连线应推荐「自己 → 目标」。");
        Require(SpawnAdvice.FromPath("vfx/omen/eff/a.avfx").Spawn == PresetSpawn.Ground &&
                SpawnAdvice.FromPath(PresetLibrary.FanPath).Spawn == PresetSpawn.Self, "读不到文件时的推荐错误。");
        byte[] particle(int value) => Chunk("Ptcl", Chunk("LpSt", new byte[4]), Chunk("PrVT", BitConverter.GetBytes(value)));
        bool paints(params int[] kinds) => SpawnAdvice.FromEffect(Chunk("AVFX", [.. kinds.Select(particle), Chunk("Bind", kind(0), start)])) is { Spawn: PresetSpawn.Self, PaintsFloor: true };
        Require(paints(5, 10) && paints(11, 8) && !paints(1, 2, 5, 8) && !paints() && !SpawnAdvice.FromPath(PresetLibrary.FanPath).PaintsFloor, "应只认出带贴花的特效。");
        Require(FloorAdvice.Warning(true, 100, 0) is { } high && high.Contains("高出地板 100 米") && FloorAdvice.Warning(true, -3.5f, 0) is { } low && low.Contains("低于地板 3.5 米"),
            "离地板太远时应提醒。");
        Require(FloorAdvice.Warning(false, 100, 0) == null && FloorAdvice.Warning(true, 0.04f, 0) == null && FloorAdvice.Warning(true, 21, 20.5f) == null &&
                FloorAdvice.Warning(true, 100, null) == null && FloorAdvice.Warning(true, null, 0) == null && FloorAdvice.Warning(true, float.NaN, 0) == null,
            "没有贴花、站在地板上或不知道地板时不应提醒。");
        try { SpawnAdvice.FromEffect(new byte[12]); throw new InvalidOperationException("损坏的文件不应给出推荐。"); }
        catch (InvalidDataException) { }
        const string path = "vfx/lockon/eff/test.avfx";
        var library = new PresetLibrary(Path.Combine(directory, "播放位置"));
        library.SavePreset(path, "头顶标记", "", PresetLibrary.DefaultGroup, select: true);
        var preset = library.Presets.Single(p => p.Path == path);
        Require(preset.KnownSpawn == null, "新预设还没有记录播放位置。");
        // M2: the size, metres for an area marker.
        var round = EffectSize.Read([(5, 2, 0), (5, 5, 0), (3, 2, 0), (3, 2, 0), (3, 7, 0), (0, 2, 0)], new(true));
        Require(round is { Shape: MarkerShape.Round, Usual: [{ Range: 3, Actions: 3 }, { Range: 5, Actions: 2 }] }, "应按使用次数排列技能范围。");
        var line = EffectSize.Read([(40, 12, 6), (40, 4, 6), (40, 12, 10), (9, 8, 4), (5, 2, 0), (30, 12, 0)], new(true));
        Require(line is { Shape: MarkerShape.Line, Usual: [{ Range: 40, Width: 6, Actions: 2 }, { Range: 40, Width: 10 }] }, "直线应推荐长和宽，不计冲锋和没有宽度的。");
        var cross = EffectSize.Read([(40, 11, 6), (40, 11, 6), (20, 11, 5), (5, 1, 0)], new(true));
        Require(cross is { Shape: MarkerShape.Cross, Usual: [{ Range: 40, Width: 6, Actions: 2 }, { Range: 20, Width: 5 }], Turns: [0, MathF.PI / 2] } && line.Turns is [0], "十字应推荐长和宽，放两条，第二条转 90 度。");
        Require(EffectSize.For(cross, null, null, null).Scale == new EffectScale(3, 5.4, 40), "长 40 宽 6 的十字应为 3 / 5.4 / 40。");
        Require(EffectSize.Read([(5, 2, 0), (6, 1, 0), (8, 6, 0), (8, 6, 0), (8, 6, 0), (40, 11, 6)], new(true)) is { Shape: MarkerShape.Round, Usual.Length: 0 }, "形状混杂的圆形提示不应拿到十字的长宽。");
        Require(EffectSize.ShapeOf(0, 11) == 11 && EffectSize.ShapeOf(2, 11) == 2, "提示自己写了形状时，应以它为准。");
        Require(EffectSize.Read([], new(false)) is { Shape: MarkerShape.Round, Usual.Length: 0, Height.Held: false }, "没有技能的提示不应有推荐。");
        Require(EffectSize.For(EffectSize.Read([(80, 12, 5)], new(false)), null, null, null).Scale == new EffectScale(2.5, 2.5, 80), "土魔剑不锁高度，应为 2.5 / 2.5 / 80。");
        Require(EffectSize.For(line, 1, null, null) == new EffectDimensions(40, 6, 5.4), "只有长度的旧直线预设应改用推荐值。");
        Require(EffectSize.For(line, 20, 4, 3).Scale == new EffectScale(2, 3, 20), "填过的长宽高应照用。");
        Require(EffectSize.For(round, null, null, null).Scale == new EffectScale(3, 5.4, 3), "锁高度的范围提示应为宽度的 1.8 倍。");
        // As the game's own code: a tower of 2 to 5 metres, a small and a large circle, and a row with a limit.
        Require(new[] { 0.5, 2, 4, 5, 40 }.Select(new MarkerHeight(true).For).SequenceEqual([1.8, 3.6, 7.2, 7.2, 7.2]), "锁高度的范围提示应限制在 1.8 到 7.2 倍。");
        Require(new MarkerHeight(false).For(40) == 40 && new MarkerHeight(true, 4).For(10) == 4 && new MarkerHeight(true, 4).For(1) == 1.8, "不锁高度的应和宽度一样；有上限的不应超过。");
        Require(MarkerHeight.Of([(new(false), 1), (new(true), 11)]).Held && MarkerHeight.Of([(new(false), 0)]) == new MarkerHeight(false), "同一个文件有几行时应取技能最多的一行。");
        Require(EffectSize.For(null, 2, null, null).Scale == new EffectScale(2, 2, 2) && EffectSize.For(null, null, null, null).Scale == EffectScale.One, "其他特效应整体放大。");
        Require(EffectSize.Valid(0) == null && EffectSize.Valid(double.NaN) == null && EffectSize.Valid(201) == null && EffectSize.Valid(5.004) == 5, "特效大小的范围检查错误。");
        Require(EffectSize.For(EffectSize.Read([(50, 12, 10)], new(true)), 50, 10, 2).Height == 2, "填过的高度应照用。");
        library.SetSize(path, 8, 4, 2.5);
        library.SavePreset(path, "头顶标记", "", PresetLibrary.DefaultGroup);
        Require(new PresetLibrary(Path.Combine(directory, "播放位置")).Presets.Single(p => p.Path == path) is { Size: 8, Width: 4, Height: 2.5 }, "大小应记进预设，编辑时不丢。");
        library.SetSpawn(path, PresetSpawn.Link);
        Require(library.Presets.Single(p => p.Path == path) is { Spawn: "link", KnownSpawn: PresetSpawn.Link }, "「自己 → 目标」应能记进预设。");
        library.SetSpawn(path, PresetSpawn.Target);
        library.SavePreset(path, "改了名字", "备注", PresetLibrary.DefaultGroup);
        Require(library.Presets.Single(p => p.Path == path) is { KnownSpawn: PresetSpawn.Target, Name: "改了名字" },
            "编辑预设不应丢掉播放位置。");
        Require(new PresetLibrary(Path.Combine(directory, "播放位置")).Presets.Single(p => p.Path == path).KnownSpawn == PresetSpawn.Target,
            "播放位置应保存在本机预设库。");
        string file = Path.Combine(directory, "带播放位置.json");
        library.ExportFile(file, [path], [PresetLibrary.DefaultGroup]);
        var shared = JsonNode.Parse(File.ReadAllText(file))!["presets"]!.AsArray().Single()!;
        Require((string?)shared["spawn"] == "target", "分享文件应带上播放位置。");
        Require((double?)shared["size"] == 8 && (double?)shared["width"] == 4 && (double?)shared["height"] == 2.5, "分享文件应带上大小。");
        shared["spawn"] = "sideways";
        var pack = JsonNode.Parse(File.ReadAllText(file))!;
        pack["presets"]![0]!["spawn"] = "sideways";
        pack["presets"]![0]!["size"] = -3;
        pack["presets"]![0]!["width"] = 999;
        File.WriteAllText(file, pack.ToJsonString());
        var other = new PresetLibrary(Path.Combine(directory, "接收播放位置"));
        other.ImportFile(file);
        Require(other.Presets.Single(p => p.Path == path)is { KnownSpawn: null, Size: null, Width: null }, "无法识别的播放位置和大小应当作未知。");

        // M2f: a set of effects, played together.
        const string set = PresetLibrary.SetFolder + "b1/flr_on.avfx";
        void Write(string parts) => File.WriteAllText(file, "{\"schema\":\"vfx-recorder-preset-pack\",\"version\":1,\"groups\":[\"g\"],\"presets\":[{\"path\":\"" + set + "\",\"name\":\"整套\",\"note\":\"\",\"group\":\"g\"" + parts + "}]}");
        PresetLibrary Imported(string name, string parts) { Write(parts); var l = new PresetLibrary(Path.Combine(directory, name)); l.ImportFile(file); return l; }
        var sets = Imported("整套", ",\"parts\":[{\"path\":\"bg/a/B.avfx\"},{\"path\":\"bg/a/c.avfx\",\"x\":3,\"turn\":90,\"scaleY\":2}]");
        sets.SavePreset(set, "改名", "", PresetLibrary.DefaultGroup);
        var kept = new PresetLibrary(Path.Combine(directory, "整套")).Presets.Single(p => p.Path == set);
        Require(kept is { IsSet: true, Name: "改名", Parts: [{ Path: "bg/a/b.avfx", ScaleX: 1 }, { X: 3, Turn: 90, ScaleX: 1, ScaleY: 2 }] }, "整套的部件应能导入、保存，编辑时不丢。");
        Require(Imported("缺部件", "").Presets.Single(p => p.Path == set) is { IsSet: true, Parts: null } &&
            Imported("坏大小", ",\"parts\":[{\"path\":\"bg/a/b.avfx\",\"scaleX\":0}]").Presets.Single(p => p.Path == set).Parts == null &&
            Imported("坏路径", ",\"parts\":[{\"path\":\"bg/a/b.avfx\"},{\"path\":\"x\"}]").Presets.Single(p => p.Path == set).Parts == null, "部件不全的整套不应能播放，也不应弄坏预设库。");
        var (at, facing) = kept.Parts![1].Place(new(10, 1, 20), MathF.PI / 2);
        Require(System.Numerics.Vector3.Distance(at, new(10, 1, 17)) < 0.001f && Math.Abs(facing - MathF.PI) < 0.001f, "部件应跟着角色的朝向摆放。");

        // The adapter binds by member shape, plays each way, sees what VFXEditor shows and clears it.
        var editor = VfxEditorPlayback.Bind(typeof(VfxEditor.Spawn.VfxSpawn).Assembly);
        editor.Play("vfx/a.avfx", PresetSpawn.Ground);
        editor.Play("vfx/b.avfx", PresetSpawn.Self);
        editor.Play("vfx/c.avfx", PresetSpawn.Target);
        var shown = editor.Spawned();
        Require(shown.Select(s => (s.Path, s.Spawn)).SequenceEqual([("vfx/a.avfx", PresetSpawn.Ground),
                ("vfx/b.avfx", PresetSpawn.Self), ("vfx/c.avfx", (PresetSpawn?)PresetSpawn.Target)]) && editor.IsActive,
            "应能读出 VFXEditor 里每个预览的路径和播放方式。");
        Require(!editor.CanLink, "没有核对过的列表结构不应支持「自己 → 目标」。");
        VfxEditor.Spawn.VfxSpawn.HasTarget = false;
        int before = editor.Spawned().Count;
        editor.Play("vfx/d.avfx", PresetSpawn.Target);
        Require(editor.Spawned().Count == before, "没有目标时 VFXEditor 不播放，录制器据此提示。");
        Require(!editor.Remove(editor.Spawned()[0].Key) && editor.IsActive, "不知道怎样单独移除时不应动它。");
        editor.Clear();
        Require(!editor.IsActive && editor.Spawned().Count == 0, "停止应清掉所有预览。");
        try
        {
            VfxEditorPlayback.Bind(typeof(PlaybackChecks).Assembly.GetType("System.Object")?.Assembly ?? typeof(object).Assembly);
            throw new InvalidOperationException("没有 VfxSpawn 的程序集不应绑定成功。");
        }
        catch (InvalidOperationException e) when (e.Message.Contains("不兼容")) { }
        var older = VfxEditorPlayback.Bind(typeof(VfxEditor.Spawn.VfxSpawn1946), "1.9.4.6");
        older.Play("vfx/a.avfx", PresetSpawn.Ground);
        older.Play("vfx/b.avfx", PresetSpawn.Self);
        Require(older.Spawned().Select(s => (s.Path, s.Spawn)).SequenceEqual([("vfx/a.avfx", PresetSpawn.Ground),
            ("vfx/b.avfx", (PresetSpawn?)PresetSpawn.Self)]), "应能读出 1.9.4.6 的预览列表。");
        var mine = (VfxEditor.Spawn.Effect)older.Spawned()[0].Key;
        Require(older.Remove(mine) && mine.Removed == 1 && !older.Remove(mine) && mine.Removed == 1 && older.Spawned() is [{ Path: "vfx/b.avfx" }],
            "应只移除指定的一个预览，不碰用户自己放的，也不重复移除。");
        try
        {
            VfxEditorPlayback.Bind(typeof(VfxEditor.Spawn.VfxSpawnUnknown), "");
            throw new InvalidOperationException("读不懂的预览列表不应绑定成功。");
        }
        catch (InvalidOperationException e) when (e.Message.Contains("不兼容")) { }
        Installed();
        var arena = new SpawnAdvice(PresetSpawn.Ground, "");
        Require(new PresetSpawn?[] { null, PresetSpawn.Self, PresetSpawn.Target }.All(s => arena.Settle("bg/a.avfx", s) == PresetSpawn.Ground) &&
            arena.Settle("vfx/omen/eff/a.avfx", PresetSpawn.Self) == PresetSpawn.Self &&
            new SpawnAdvice(PresetSpawn.Self, "").Settle("bg/a.avfx", PresetSpawn.Target) == PresetSpawn.Target, "没有挂点的场地特效应只放在脚下，其他的照所选。");
        Fade();
        OwnPlaybackChecks.Run();
        Console.WriteLine("Playback checks passed.");
    }

    // R3i: an effect object as the game leaves it after a play, with whatever was in the four unset fields.
    private static unsafe void Fade()
    {
        byte* memory = stackalloc byte[0x400], copy = stackalloc byte[0x400];
        void Make(uint flags, float far, float end, float usedStart, float usedEnd, float standard = 80)
        {
            new Span<byte>(memory, 0x400).Fill(0xA5);
            *(uint*)(memory + EffectFade.Flags) = flags;
            for (int i = 0; i < 4; i++) ((float*)(memory + EffectFade.Color))[i] = 1;
            var current = (float*)(memory + EffectFade.Current);
            (current[0], current[1], current[2], current[3]) = (0, 0, usedStart, usedEnd);
            var own = (float*)(memory + EffectFade.Own);
            (own[0], own[1], own[2], own[3]) = (3, float.NaN, far, end);
            *(float*)(memory + EffectFade.DefaultEnd) = standard;
            new Span<byte>(memory, 0x400).CopyTo(new Span<byte>(copy, 0x400));
        }
        // How the game fades: fully gone from the end on.
        bool Shown(float distance)
        {
            var current = (float*)(memory + EffectFade.Current);
            return !(current[3] > current[2] && distance >= current[3]);
        }
        Make(0x928, 0, 0, 72, 80);
        Require(Shown(61) && !Shown(157), "未处理时 80 米以外应看不见。");
        foreach (var (far, end, start, stop) in new[] { (0f, 0f, 72f, 80f), (-1f, 0f, 72f, 80f), (5f, 90f, 5f, 90f), (float.NaN, 1e-30f, float.NaN, 1e-30f), (7f, 8f, 0f, 0f) })
        {
            Make(0x928, far, end, start, stop);
            Require(EffectFade.Open((nint)memory, out string before) == EffectFade.Result.Opened && before.Length > 0 && Shown(61) && Shown(157), "应取消远处淡出。");
            for (int i = 0; i < 0x400; i++)
                Require(memory[i] == copy[i] || i is >= EffectFade.Current and < EffectFade.Current + 16 or >= EffectFade.Own and < EffectFade.Own + 16, "只应改淡出的距离。");
        }
        foreach (var make in new Action[] { () => Make(0x920, 0, 0, 72, 80), () => Make(0x928, 0, 0, 72, 80, 60), () => Make(0x928, 0, 0, 10, 20), () => Make(0x928, 5, 90, 72, 80),
            () => { Make(0x928, 0, 0, 72, 80); *(float*)(memory + EffectFade.Color) = 2; *(float*)(copy + EffectFade.Color) = 2; } })
        {
            make();
            Require(EffectFade.Open((nint)memory, out _) != EffectFade.Result.Opened && new Span<byte>(memory, 0x400).SequenceEqual(new Span<byte>(copy, 0x400)), "对不上时不应写入。");
        }
        Require(EffectFade.Open(0, out _) == EffectFade.Result.NotFaded, "没有对象时不应处理。");
    }

    // The stand-ins above are only as good as what they copy. With VFXEDITOR_DLL and DALAMUD_DIR set,
    // bind to the real assembly and read entries of its own types. Nothing is played.
    private static void Installed()
    {
        if (Environment.GetEnvironmentVariable("VFXEDITOR_DLL") is not { Length: > 0 } dll ||
            Environment.GetEnvironmentVariable("DALAMUD_DIR") is not { Length: > 0 } dalamud) return;
        string[] folders = [Path.GetDirectoryName(dll)!, dalamud];
        System.Runtime.Loader.AssemblyLoadContext.Default.Resolving += (context, name) =>
            folders.Select(f => Path.Combine(f, name.Name + ".dll")).Where(File.Exists).Select(context.LoadFromAssemblyPath).FirstOrDefault();
        var assembly = System.Runtime.Loader.AssemblyLoadContext.Default.LoadFromAssemblyPath(dll);
        var editor = VfxEditorPlayback.Bind(assembly);
        var vfxs = (System.Collections.IDictionary)assembly.GetType("VfxEditor.Spawn.VfxSpawn")!.GetField("Vfxs")!.GetValue(null)!;
        var item = assembly.GetType("VfxEditor.Spawn.VfxSpawnItem")!;
        var kind = assembly.GetType("VfxEditor.Spawn.SpawnType")!;
        var effect = System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(assembly.GetType("VfxEditor.Structs.Vfx.StaticVfx")!);
        object entry = Activator.CreateInstance(item, PresetLibrary.FanPath, Enum.Parse(kind, "Self"), false)!;
        var types = vfxs.GetType().GetGenericArguments();
        if (types[1] != item) entry = Activator.CreateInstance(types[1], effect, entry)!;
        vfxs.Add(types[0] == typeof(nint) ? (object)(nint)1 : effect, entry);
        Require(editor.IsActive && editor.Spawned() is [{ Path: PresetLibrary.FanPath, Spawn: PresetSpawn.Self }],
            "读不出已安装的 VFXEditor 的预览列表。");
        if (editor.CanResize) editor.Resize(effect, new(5, 1, 5));   // listed, without a game object: its own code returns at once
        vfxs.Clear();
        Require(editor.CanResize, "已安装的 VFXEditor 应能调整大小。");
        editor.Resize(effect, new(5, 1, 5));   // no longer listed: must not reach the game
        Require(editor.CanArrange, "已安装的 VFXEditor 应能摆放整套的部件。");
        editor.Arrange(effect, new(1, 2, 3), 1, new(5, 1, 5));
        Require(new[] { "StaticVfx", "ActorVfx" }.All(t => assembly.GetType("VfxEditor.Structs.Vfx." + t)!.GetMethod("Remove", Type.EmptyTypes) != null),
            "已安装的 VFXEditor 应能单独移除一个特效。");
        Require(editor.CanLink, "已安装的 VFXEditor 应支持「自己 → 目标」。");
        foreach (var (from, to) in new (nint, nint)[] { (0, 1), (1, 0), (1, 1) })
            try { editor.PlayLink("vfx/a.avfx", from, to); throw new Exception("缺少目标时不应播放。"); }
            catch (InvalidOperationException e) when (e.Message.Contains("选中")) { }
        Require(!editor.IsActive, "被拒绝的播放不应留下记录。");
        OnCharacter(editor, vfxs, assembly.GetType("VfxEditor.Structs.Vfx.ActorVfx")!, Activator.CreateInstance(item, PresetLibrary.FanPath, Enum.Parse(kind, "Self"), false)!);
        Console.WriteLine($"Installed VFXEditor {editor.Version}: playback list is readable.");
    }

    // M2c crashed the game here: what hangs on a character has no scale, and its memory is something else.
    private static unsafe void OnCharacter(VfxEditorPlayback editor, System.Collections.IDictionary vfxs, Type type, object entry)
    {
        byte* memory = stackalloc byte[0x400];
        new Span<byte>(memory, 0x400).Fill(0xA5);
        var effect = System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(type);
        var handle = type.GetField("Vfx")!;
        handle.SetValue(effect, System.Reflection.Pointer.Box(memory, handle.FieldType));
        vfxs.Add(effect, entry);
        editor.Resize(effect, new(5, 8, 50));
        editor.Arrange(effect, new(1, 2, 3), 1, new(5, 8, 50));
        nint address = editor.EffectAddress(effect);
        vfxs.Clear();
        Require(!editor.IsPlaced(effect) && address == 0 && !new Span<byte>(memory, 0x400).ContainsAnyExcept((byte)0xA5), "挂在角色身上的特效不能调整大小，也不能当作场景里的特效读取。");
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
