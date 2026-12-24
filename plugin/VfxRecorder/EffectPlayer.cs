using System.Numerics;

namespace VfxRecorder;

// U3: who puts an effect into the game. The recorder does it itself (OwnPlayback); VFXEditor stays as the
// other way (VfxEditorPlayback). Framework thread only.
internal interface IEffectPlayer
{
    bool CanResize { get; }
    bool CanArrange { get; }
    void Play(string path, PresetSpawn spawn);
    bool PlayLink(string path, nint from, nint to);
    void ClearLinks(string? path = null);
    void Resize(object key, EffectScale scale);
    void Arrange(object key, Vector3 position, float turn, EffectScale scale);
    // The game object of an effect placed in the scene; 0 for any other.
    nint EffectAddress(object key);
    bool Remove(object key);
    void Clear();
    // On screen now: key, path and how each was played; a tether has no way.
    List<(object Key, string Path, PresetSpawn? Spawn)> Spawned();
}

// The game's own functions. `Gone` comes for every effect the game takes away, whoever made it, before its
// memory is given back, and on whatever thread the game does it.
internal interface IEffectCalls
{
    event Action<nint>? Gone;
    nint CreatePlaced(string path);
    void StartPlaced(nint effect);
    void MovePlaced(nint effect, Vector3 position, float turn);
    void ScalePlaced(nint effect, Vector3 scale);
    void ApplyPlaced(nint effect);
    void RemovePlaced(nint effect);
    nint CreateAttached(string path, nint from, nint to);
    void RemoveAttached(nint effect);
    // Still the object that was made: something else may be in its memory.
    bool IsPlaced(nint effect);
    bool IsAttached(nint effect);
}

// An effect the game has ended is never touched again: the game takes a finished one away by itself, and
// taking it away twice crashes the game.
internal sealed class OwnPlayback : IEffectPlayer, IDisposable
{
    internal readonly record struct Character(ulong Id, nint Address, Vector3 Position, float Turn);

    private sealed class Effect(nint address, string path, PresetSpawn spawn, Character? holder)
    {
        internal nint Address => address;
        internal string Path => path;
        internal PresetSpawn Spawn => spawn;
        internal Character? Holder => holder;
        internal bool Placed => spawn == PresetSpawn.Ground;
    }

    private readonly IEffectCalls calls;
    private readonly Func<PresetSpawn, Character?> character;
    private readonly Func<string, bool> exists;
    private readonly List<Effect> effects = [];   // the lock: it is told of an end on any thread

    internal OwnPlayback(IEffectCalls calls, Func<PresetSpawn, Character?> character, Func<string, bool> exists)
    {
        (this.calls, this.character, this.exists) = (calls, character, exists);
        calls.Gone += Ended;
    }

    public bool CanResize => true;
    public bool CanArrange => true;
    internal bool IsActive { get { lock (effects) return effects.Count > 0; } }

    private void Ended(nint address)
    {
        lock (effects) effects.RemoveAll(e => e.Address == address);
    }

    private void Add(Effect effect)
    {
        lock (effects) effects.Add(effect);
    }

    private bool Listed(object key)
    {
        lock (effects) return key is Effect effect && effects.Contains(effect);
    }

    private void RequireFile(string path)
    {
        // The game gets this path directly: a missing file must not reach it.
        if (!exists(path)) throw new InvalidOperationException("游戏里没有这个特效文件。");
    }

    public void Play(string path, PresetSpawn spawn)
    {
        RequireFile(path);
        if (character(spawn) is not { Address: not 0 } at)
            throw new InvalidOperationException(spawn == PresetSpawn.Target ? "「目标」需要先选中一个目标。" : "读取不到当前角色，请等登录完成。");
        if (spawn != PresetSpawn.Ground)
        {
            nint attached = calls.CreateAttached(path, at.Address, at.Address);
            if (attached == 0) throw new InvalidOperationException("游戏没有放出这个特效。角色可能还在载入或没有显示，请稍后再试。");
            Add(new(attached, path, spawn, at));
            return;
        }
        nint placed = calls.CreatePlaced(path);
        if (placed == 0) throw new InvalidOperationException("游戏没有放出这个特效，请稍后再试。");
        Add(new(placed, path, spawn, null));
        calls.StartPlaced(placed);
        calls.MovePlaced(placed, at.Position, at.Turn);
        calls.ApplyPlaced(placed);
    }

    public bool PlayLink(string path, nint from, nint to)
    {
        if (from == 0 || to == 0 || from == to) throw new InvalidOperationException("「自己 → 目标」需要先选中自己以外的一个目标。");
        RequireFile(path);
        // Tethers do not end by themselves: another one on top would only be brighter.
        ClearLinks();
        nint effect = calls.CreateAttached(path, from, to);
        if (effect == 0) return false;
        Add(new(effect, path, PresetSpawn.Link, null));   // its two characters are watched by the caller
        return true;
    }

    public void ClearLinks(string? path = null) => RemoveWhere(e => e.Spawn == PresetSpawn.Link && (path == null || e.Path == path));

    public void Resize(object key, EffectScale scale)
    {
        if (!CanTouch(key, out nint address)) return;
        calls.ScalePlaced(address, new((float)scale.X, (float)scale.Y, (float)scale.Z));
        calls.ApplyPlaced(address);
    }

    public void Arrange(object key, Vector3 position, float turn, EffectScale scale)
    {
        if (!CanTouch(key, out nint address)) return;
        calls.MovePlaced(address, position, turn);
        Resize(key, scale);
    }

    // Only what is placed in the scene has a position and a scale (M2c).
    private bool CanTouch(object key, out nint address)
    {
        address = EffectAddress(key);
        return address != 0;
    }

    public nint EffectAddress(object key) => key is Effect { Placed: true } effect && Listed(key) && calls.IsPlaced(effect.Address) ? effect.Address : 0;

    public bool Remove(object key)
    {
        if (key is not Effect effect) return false;
        lock (effects) if (!effects.Remove(effect)) return false;   // off the list first: it goes only once
        if (effect.Placed && calls.IsPlaced(effect.Address)) calls.RemovePlaced(effect.Address);
        else if (!effect.Placed && calls.IsAttached(effect.Address)) calls.RemoveAttached(effect.Address);
        return true;
    }

    public void Clear() => RemoveWhere(_ => true);

    // What hangs on a character goes with it, also when another one has taken its place.
    internal void DropLost(Func<Character, bool> here) => RemoveWhere(e => e.Holder is { } holder && !here(holder));

    private void RemoveWhere(Func<Effect, bool> which)
    {
        Effect[] chosen;
        lock (effects) chosen = effects.Where(which).ToArray();
        foreach (var effect in chosen) Remove(effect);
    }

    public List<(object Key, string Path, PresetSpawn? Spawn)> Spawned()
    {
        lock (effects) return effects.Select(e => ((object)e, e.Path, e.Spawn == PresetSpawn.Link ? null : (PresetSpawn?)e.Spawn)).ToList();
    }

    public void Dispose()
    {
        Clear();
        calls.Gone -= Ended;
    }
}
