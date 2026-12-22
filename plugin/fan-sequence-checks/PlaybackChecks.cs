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
    public static class VfxSpawn1946
    {
        public static readonly Dictionary<object, VfxSpawnItem> Vfxs = [];
        public static bool IsActive => Vfxs.Count > 0;
        public static void OnGround(string path, bool canLoop) => Vfxs[new object()] = new VfxSpawnItem(path, SpawnType.Ground);
        public static void OnSelf(string path, bool canLoop) => Vfxs[new object()] = new VfxSpawnItem(path, SpawnType.Self);
        public static void OnTarget(string path, bool canLoop) => Vfxs[new object()] = new VfxSpawnItem(path, SpawnType.Target);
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
        // How a preset is played: guessed from the path until it is known, kept by the edit form and in shared files.
        Require(EffectPreset.GuessSpawn("vfx/omen/eff/general_1bxf.avfx") == PresetSpawn.Ground &&
                EffectPreset.GuessSpawn("vfx/lockon/eff/tank_lockon01i.avfx") == PresetSpawn.Self &&
                EffectPreset.GuessSpawn("vfx/channeling/eff/chn_m0117_0c.avfx") == PresetSpawn.Target &&
                EffectPreset.GuessSpawn(PresetLibrary.FanPath) == PresetSpawn.Ground, "按路径推测播放位置错误。");
        const string path = "vfx/lockon/eff/test.avfx";
        var library = new PresetLibrary(Path.Combine(directory, "播放位置"));
        library.SavePreset(path, "头顶标记", "", PresetLibrary.DefaultGroup, select: true);
        var preset = library.Presets.Single(p => p.Path == path);
        Require(preset.KnownSpawn == null && preset.PlaySpawn == PresetSpawn.Self, "新预设应按路径推测。");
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
        shared["spawn"] = "sideways";
        var pack = JsonNode.Parse(File.ReadAllText(file))!;
        pack["presets"]![0]!["spawn"] = "sideways";
        File.WriteAllText(file, pack.ToJsonString());
        var other = new PresetLibrary(Path.Combine(directory, "接收播放位置"));
        other.ImportFile(file);
        Require(other.Presets.Single(p => p.Path == path).KnownSpawn == null, "无法识别的播放位置应当作未知。");

        // The adapter binds by member shape, plays each way, sees what VFXEditor shows and clears it.
        var editor = VfxEditorPlayback.Bind(typeof(VfxEditor.Spawn.VfxSpawn).Assembly);
        editor.Play("vfx/a.avfx", PresetSpawn.Ground);
        editor.Play("vfx/b.avfx", PresetSpawn.Self);
        editor.Play("vfx/c.avfx", PresetSpawn.Target);
        var shown = editor.Spawned();
        Require(shown.Select(s => (s.Path, s.Spawn)).SequenceEqual([("vfx/a.avfx", PresetSpawn.Ground),
                ("vfx/b.avfx", PresetSpawn.Self), ("vfx/c.avfx", (PresetSpawn?)PresetSpawn.Target)]) && editor.IsActive,
            "应能读出 VFXEditor 里每个预览的路径和播放方式。");
        VfxEditor.Spawn.VfxSpawn.HasTarget = false;
        int before = editor.Spawned().Count;
        editor.Play("vfx/d.avfx", PresetSpawn.Target);
        Require(editor.Spawned().Count == before, "没有目标时 VFXEditor 不播放，录制器据此提示。");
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
        try
        {
            VfxEditorPlayback.Bind(typeof(VfxEditor.Spawn.VfxSpawnUnknown), "");
            throw new InvalidOperationException("读不懂的预览列表不应绑定成功。");
        }
        catch (InvalidOperationException e) when (e.Message.Contains("不兼容")) { }
        Installed();
        Console.WriteLine("Playback checks passed.");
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
        vfxs.Clear();
        Console.WriteLine($"Installed VFXEditor {editor.Version}: playback list is readable.");
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
