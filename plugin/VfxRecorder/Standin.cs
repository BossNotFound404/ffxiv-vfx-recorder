using System.Numerics;

namespace VfxRecorder;

// What a stand-in needs from the game, apart so that its life can be tested without it.
internal interface IStandinActors
{
    bool TryCreate(out uint index, out nint address);
    nint AddressAt(uint index);
    void Dress(nint address, nint source, Vector3 position, float rotation);
    bool ReadyToDraw(nint address);
    void Show(nint address);
    void Fade(nint address, float opacity);
    void Delete(uint index);
}

// S11c: one character that only this computer sees, as the far end of a tether where there is no
// target. At most one. A slot is only deleted while it still holds the character made here: the
// game may have cleared it and given it to another.
internal sealed class Standin(IStandinActors actors)
{
    internal const long LoadLimitMs = 5000;
    internal const float LeastOpacity = 0.01f;   // as the studio plugin does for the player
    private uint index;
    private nint address;
    private long deadline;

    private float opacity = 1;

    // Kept for the next one too. Only the character fades: a tether on it keeps its own brightness.
    internal float Opacity
    {
        get => opacity;
        set
        {
            opacity = float.IsFinite(value) ? Math.Clamp(value, LeastOpacity, 1) : 1;
            if (Alive) actors.Fade(address, opacity);
        }
    }

    internal bool Shown { get; private set; }
    internal bool Exists => address != 0;
    internal nint Address => address;
    internal Vector3 Position { get; private set; }
    internal bool Alive => address != 0 && actors.AddressAt(index) == address;

    internal void Place(nint source, Vector3 position, float rotation, long now)
    {
        if (source == 0) throw new InvalidOperationException("角色还没有载入，不能放替身。");
        Remove();
        if (!actors.TryCreate(out uint slot, out nint made) || made == 0)
            throw new InvalidOperationException("游戏没有空位再放一个角色，替身没有创建。");
        (index, address, Position, deadline, Shown) = (slot, made, position, now + LoadLimitMs, false);
        try
        {
            actors.Dress(made, source, position, rotation);
            actors.Fade(made, opacity);   // copying the player also copies the player's own opacity
        }
        catch { Remove(); throw; }
    }

    // Every frame. Returns what the user should know, if anything.
    internal string? Tick(long now)
    {
        if (!Exists) return null;
        if (!Alive) { Forget(); return "替身已被游戏移除，需要时请重新放置。"; }
        if (Shown) return null;
        if (actors.ReadyToDraw(address)) { actors.Show(address); Shown = true; return null; }
        if (now < deadline) return null;
        Remove();
        return "替身的模型没有加载出来，已移除。请再试一次。";
    }

    internal void Remove()
    {
        if (!Exists) return;
        bool mine = Alive;
        uint slot = index;
        Forget();   // first: a failing deletion must not be repeated every frame
        if (mine) actors.Delete(slot);
    }

    private void Forget() => (index, address, Shown) = (0, 0, false);
}
