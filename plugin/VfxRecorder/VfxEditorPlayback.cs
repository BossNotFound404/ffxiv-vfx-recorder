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
    // How to read one entry of Vfxs: 1.9.4.6 keeps BaseVfx -> VfxSpawnItem, later versions
    // keep handle -> (BaseVfx, VfxSpawnItem).
    private readonly FieldInfo? tupleItem;
    private readonly FieldInfo itemPath, itemType;
    // For a tether: the effect type its Target button creates, with the two characters apart.
    private readonly ConstructorInfo? newEffect, newItem;
    private readonly FieldInfo? effectHandle;
    private readonly MethodInfo? removeEffect;
    private readonly MethodInfo? scaleEffect, updateEffect, moveEffect, turnEffect;
    // What is placed in the scene. Only this has a position and a scale: what hangs on a character is another
    // kind of game object behind the same field, and writing a scale into that one crashes the game (M2c).
    private readonly Type? placedEffect;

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
        // Settled here: an entry that cannot be read later would look like an effect that never played.
        var value = spawned.GetType() is { IsGenericType: true } d && d.GetGenericArguments() is { Length: 2 } arguments
            ? arguments[1] : throw new InvalidOperationException(Changed);
        if (value.GetField("Path") == null) tupleItem = value.GetField("Item2");
        var item = tupleItem?.FieldType ?? value;
        itemPath = item.GetField("Path") is { } p && p.FieldType == typeof(string) ? p : throw new InvalidOperationException(Changed);
        itemType = item.GetField("Type") is { FieldType.IsEnum: true } k ? k : throw new InvalidOperationException(Changed);
        Version = version;
        // Only the form checked against 1.9.4.6 (effect -> item). Anything else leaves tethers off
        // and the three ordinary ways untouched.
        var effect = spawn.Assembly.GetType("VfxEditor.Structs.Vfx.ActorVfx");
        var key = spawned.GetType().GetGenericArguments()[0];
        if (tupleItem == null && spawn.Assembly.GetType("VfxEditor.Structs.Vfx.StaticVfx") is { } placed && key.IsAssignableFrom(placed))
        {
            placedEffect = placed;
            scaleEffect = key.GetMethod("UpdateScale", [typeof(System.Numerics.Vector3)]);
            moveEffect = key.GetMethod("UpdatePosition", [typeof(System.Numerics.Vector3)]);
            turnEffect = key.GetMethod("UpdateRotation", [typeof(float)]);
            // Applies position, scale and rotation to the game object; not public in 1.9.4.6.
            updateEffect = key.GetMethod("Update", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, null, Type.EmptyTypes, null);
        }
        if (tupleItem == null && effect != null && key.IsAssignableFrom(effect))
        {
            newEffect = effect.GetConstructor([typeof(nint), typeof(nint), typeof(string)]);
            newItem = item.GetConstructor([typeof(string), itemType.FieldType, typeof(bool)]);
            effectHandle = effect.GetField("Vfx") is { FieldType.IsPointer: true } handle ? handle : null;
            removeEffect = effect.GetMethod("Remove", Type.EmptyTypes);
        }
    }

    internal bool CanLink => newEffect != null && newItem != null && effectHandle != null && removeEffect != null;

    // From one character to another, listed as VFXEditor lists its own, so that its
    // de-spawn and the game's removal both take it off the list. False: nothing was created.
    internal unsafe bool PlayLink(string path, nint from, nint to)
    {
        if (!CanLink) throw new InvalidOperationException("这个版本的 VFXEditor 不支持「自己 → 目标」。其他播放位置不受影响。");
        if (from == 0 || to == 0 || from == to) throw new InvalidOperationException("「自己 → 目标」需要先选中自己以外的一个目标。");
        // Tethers do not end by themselves: another one on top would only be brighter. Any other one goes too:
        // only the two characters of the last tether are watched, and one that outlives its characters is not safe.
        ClearLinks();
        var effect = newEffect!.Invoke([from, to, path]);
        if (Pointer.Unbox((Pointer)effectHandle!.GetValue(effect)!) == null) return false;
        spawned.Add(effect, newItem!.Invoke([path, Enum.ToObject(itemType.FieldType, 0), false]));   // SpawnType.None: none of its own
        return true;
    }

    // Tethers only: VFXEditor's own previews always have a type.
    internal void ClearLinks(string? path = null)
    {
        if (!CanLink) return;
        foreach (var old in Spawned().Where(s => s.Spawn == null && (path == null || s.Path == path)).Select(s => s.Key).ToList())
        {
            spawned.Remove(old);
            removeEffect!.Invoke(old, null);
        }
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
        return Bind(type, assembly.GetName().Version?.ToString() ?? "");
    }

    internal static VfxEditorPlayback Bind(Type spawn, string version) => new(spawn, version);

    internal bool IsActive => active();

    // Never with its own loop: VFXEditor repeats only when its "Loop" option is on. The recorder repeats instead.
    internal void Play(string path, PresetSpawn spawn) =>
        (spawn switch { PresetSpawn.Self => self, PresetSpawn.Target => target, _ => ground })(path, false);

    internal bool CanResize => placedEffect != null && scaleEffect != null && updateEffect != null;

    internal bool IsPlaced(object key) => placedEffect != null && key.GetType() == placedEffect;

    // As many times what the effect was made.
    internal void Resize(object key, EffectScale scale)
    {
        if (!CanResize || !IsPlaced(key) || !spawned.Contains(key)) return;
        scaleEffect!.Invoke(key, [new System.Numerics.Vector3((float)scale.X, (float)scale.Y, (float)scale.Z)]);
        updateEffect!.Invoke(key, null);
    }

    internal bool CanArrange => CanResize && moveEffect != null && turnEffect != null;

    // One part of a set, where the set has it.
    internal void Arrange(object key, System.Numerics.Vector3 position, float turn, EffectScale scale)
    {
        if (!CanArrange || !IsPlaced(key) || !spawned.Contains(key)) return;
        moveEffect!.Invoke(key, [position]);
        turnEffect!.Invoke(key, [turn]);
        Resize(key, scale);
    }

    // The game object of an effect placed in the scene; 0 for any other, and when this form of the list does not tell.
    internal unsafe nint EffectAddress(object key) => IsPlaced(key) && key.GetType().GetField("Vfx") is { FieldType.IsPointer: true } field
        ? (nint)Pointer.Unbox((Pointer)field.GetValue(key)!) : 0;

    // One preview, as VFXEditor removes its own. False when this form of the list does not tell how.
    internal bool Remove(object key)
    {
        if (tupleItem != null || !spawned.Contains(key) || key.GetType().GetMethod("Remove", Type.EmptyTypes) is not { } remove) return false;
        spawned.Remove(key);
        remove.Invoke(key, null);
        return true;
    }

    // Removes every preview VFXEditor shows, also those started in the editor.
    internal void Clear() => clear();

    // The previews on screen: key, path and how each was played.
    internal List<(object Key, string Path, PresetSpawn? Spawn)> Spawned()
    {
        var list = new List<(object, string, PresetSpawn?)>();
        foreach (DictionaryEntry entry in spawned)
        {
            var item = tupleItem == null ? entry.Value : tupleItem.GetValue(entry.Value);
            if (item == null || itemPath.GetValue(item) is not string path) continue;
            var spawn = itemType.GetValue(item)?.ToString() switch
            {
                "Ground" => PresetSpawn.Ground, "Self" => PresetSpawn.Self, "Target" => PresetSpawn.Target, _ => (PresetSpawn?)null,
            };
            list.Add((entry.Key, path, spawn));
        }
        return list;
    }
}
