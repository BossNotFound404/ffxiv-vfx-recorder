using System.Collections;
using System.Reflection;

namespace VfxRecorder;

// S10: plays a preset through the public spawn controls of VFXEditor (VfxEditor.Spawn.VfxSpawn), the
// same ones as its own Spawn popup, without opening the editor. Not tied to one build: every member
// is checked by name and signature, so an update that changes them only switches playback off.
// Must be called on the framework thread, as VFXEditor's own buttons are.
internal sealed class VfxEditorPlayback
{
    internal const string Missing = "播放需要已启用的 VFXEditor。没有它也能录制，只是要自己播放特效。";
    private const string Changed = "这个版本的 VFXEditor 与录制器不兼容，播放已停用。仍可在 VFXEditor 里自己播放。";
    private readonly Action<string, bool> ground, self, target;
    private readonly Action clear;
    private readonly Func<bool> active;
    private readonly IDictionary spawned;

    internal string Version { get; }

    private VfxEditorPlayback(Type spawn, string version)
    {
        const BindingFlags flags = BindingFlags.Public | BindingFlags.Static | BindingFlags.DeclaredOnly;
        Action<string, bool> Spawner(string name) => spawn.GetMethod(name, flags, null, [typeof(string), typeof(bool)], null) is
            { ReturnType: var r } m && r == typeof(void) ? m.CreateDelegate<Action<string, bool>>() : throw new InvalidOperationException(Changed);
        ground = Spawner("OnGround");
        self = Spawner("OnSelf");
        target = Spawner("OnTarget");
        clear = spawn.GetMethod("Clear", flags, null, Type.EmptyTypes, null) is { ReturnType: var c } m && c == typeof(void)
            ? m.CreateDelegate<Action>() : throw new InvalidOperationException(Changed);
        active = spawn.GetProperty("IsActive", flags)?.GetGetMethod() is { ReturnType: var a } g && a == typeof(bool)
            ? g.CreateDelegate<Func<bool>>() : throw new InvalidOperationException(Changed);
        spawned = spawn.GetField("Vfxs", flags)?.GetValue(null) as IDictionary ?? throw new InvalidOperationException(Changed);
        Version = version;
    }

    // `loaded`: whether Dalamud has this assembly as the loaded VFXEditor plugin.
    internal static VfxEditorPlayback Find(Func<Assembly, bool> isLoaded)
    {
        var candidates = AppDomain.CurrentDomain.GetAssemblies().Where(a => !a.IsDynamic && a.GetName().Name == "VFXEditor").ToArray();
        var loaded = candidates.Where(isLoaded).Take(2).ToArray();
        if (loaded.Length != 1) throw new InvalidOperationException(Missing);
        return Bind(loaded[0]);
    }

    internal static VfxEditorPlayback Bind(Assembly assembly)
    {
        var type = assembly.GetType("VfxEditor.Spawn.VfxSpawn");
        if (type is not { IsPublic: true, IsAbstract: true, IsSealed: true }) throw new InvalidOperationException(Changed);
        return new VfxEditorPlayback(type, assembly.GetName().Version?.ToString() ?? "");
    }

    internal bool IsActive => active();

    // Never with its own loop: VFXEditor repeats only when its "Loop" option is on. The recorder repeats instead.
    internal void Play(string path, PresetSpawn spawn) =>
        (spawn switch { PresetSpawn.Self => self, PresetSpawn.Target => target, _ => ground })(path, false);

    // Removes every preview VFXEditor shows, also those started in the editor.
    internal void Clear() => clear();

    // The previews on screen: key, path and how each was played.
    internal List<(object Key, string Path, PresetSpawn? Spawn)> Spawned()
    {
        var list = new List<(object, string, PresetSpawn?)>();
        foreach (DictionaryEntry entry in spawned)
        {
            // Values are (BaseVfx Vfx, VfxSpawnItem Item); the item has Path and Type (Ground, Self, Target).
            var item = entry.Value?.GetType().GetField("Item2")?.GetValue(entry.Value);
            if (item?.GetType().GetField("Path")?.GetValue(item) is not string path) continue;
            var spawn = item.GetType().GetField("Type")?.GetValue(item)?.ToString() switch
            {
                "Ground" => PresetSpawn.Ground, "Self" => PresetSpawn.Self, "Target" => PresetSpawn.Target, _ => (PresetSpawn?)null,
            };
            list.Add((entry.Key, path, spawn));
        }
        return list;
    }
}
