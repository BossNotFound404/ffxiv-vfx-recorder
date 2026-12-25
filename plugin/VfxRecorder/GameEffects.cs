using System.Numerics;
using System.Text;
using Dalamud.Hooking;
using Dalamud.Plugin.Services;

namespace VfxRecorder;

// The game's functions that make, start and remove an effect: one kind of object is placed in the scene, the
// other hangs on characters. Which functions, how to find them and in what order they are called follows
// VFXEditor (MIT, see THIRD-PARTY-NOTICES.txt). Each has to be found exactly once, otherwise none is used.
internal sealed unsafe class GameEffects : IEffectCalls, IDisposable
{
    internal readonly record struct Functions(nint CreatePlaced, nint StartPlaced, nint RemovePlaced, nint CreateAttached, nint RemoveAttached);

    private const string CreatePlacedCall = "E8 ?? ?? ?? ?? F3 0F 10 35 ?? ?? ?? ?? 48 89 43 08";
    private const string StartPlacedCall = "E8 ?? ?? ?? ?? B0 02 EB 02";
    private const string RemovePlacedStart = "40 53 48 83 EC 20 48 8B D9 48 8B 89 ?? ?? ?? ?? 48 85 C9 74 28 33 D2 E8 ?? ?? ?? ?? 48 8B 8B ?? ?? ?? ?? 48 85 C9";
    private const string CreateAttachedStart = "40 53 55 56 57 48 81 EC ?? ?? ?? ?? 0F 29 B4 24 ?? ?? ?? ?? 48 8B 05 ?? ?? ?? ?? 48 33 C4 48 89 84 24 ?? ?? ?? ?? 0F B6 AC 24 ?? ?? ?? ?? 0F 28 F3 49 8B F8";
    private const string AttachedTable = "0F 11 48 10 48 8D 05";   // followed by the address of the table; its first function removes
    private static readonly byte[] Pool = Encoding.UTF8.GetBytes("Client.System.Scheduler.Instance.VfxObject\0");

    // Client::Graphics::Scene::Object, and its functions by their place in the table.
    private const int Position = 0x50, Rotation = 0x60, Scale = 0x70, RemoveSlot = 1, ApplySlot = 5;

    private delegate nint RemovePlacedFunction(nint effect);
    private delegate nint RemoveAttachedFunction(nint effect, byte free);

    private readonly Functions game;
    private readonly IPluginLog log;
    private readonly Hook<RemovePlacedFunction> placedGone;
    private readonly Hook<RemoveAttachedFunction> attachedGone;
    private bool reported;

    public event Action<nint>? Gone;

    internal GameEffects(ISigScanner scanner, IGameInteropProvider interop, IPluginLog log)
    {
        this.log = log;
        game = Find(scanner);
        placedGone = interop.HookFromAddress<RemovePlacedFunction>(game.RemovePlaced, effect => { Tell(effect); return placedGone!.Original(effect); });
        try
        {
            attachedGone = interop.HookFromAddress<RemoveAttachedFunction>(game.RemoveAttached, (effect, free) => { Tell(effect); return attachedGone!.Original(effect, free); });
            placedGone.Enable();
            attachedGone.Enable();
        }
        catch
        {
            placedGone.Dispose();
            attachedGone?.Dispose();
            throw;
        }
    }

    internal static Functions Find(ISigScanner scanner)
    {
        nint One(string signature) => scanner.ScanAllText(signature) is [var found] ? found
            : throw new InvalidOperationException("这个游戏版本里找不到播放特效的函数，录制器不能自己播放。");
        nint Called(string signature) => One(signature) is var call ? call + 5 + *(int*)(call + 1) : 0;
        nint table = One(AttachedTable) + 7;
        table += 4 + *(int*)table;
        return new(Called(CreatePlacedCall), Called(StartPlacedCall), One(RemovePlacedStart), One(CreateAttachedStart), *(nint*)table);
    }

    // Into the game's own call: nothing may be thrown there.
    private void Tell(nint effect)
    {
        try { Gone?.Invoke(effect); }
        catch (Exception error)
        {
            if (!reported) log.Error(error, "Could not note the end of an effect");
            reported = true;
        }
    }

    private static nint Slot(nint effect, int slot) => ((nint*)*(nint*)effect)[slot];

    public bool IsPlaced(nint effect) => effect != 0 && *(nint*)effect == placedTable;
    public bool IsAttached(nint effect) => effect != 0 && *(nint*)effect == attachedTable;
    private nint placedTable, attachedTable;

    public nint CreatePlaced(string path)
    {
        nint effect;
        fixed (byte* file = Encoding.UTF8.GetBytes(path + "\0"), pool = Pool)
            effect = ((delegate* unmanaged<byte*, byte*, nint>)game.CreatePlaced)(file, pool);
        if (effect == 0) return 0;
        // Not the object it is taken for: it stays unused, which costs nothing, instead of being written to.
        if (Slot(effect, RemoveSlot) != game.RemovePlaced) throw Unexpected();
        placedTable = *(nint*)effect;
        log.Debug("Placed effect {Address:X}: {Path}", effect, path);
        return effect;
    }

    public void StartPlaced(nint effect) => ((delegate* unmanaged<nint, float, int, nint>)game.StartPlaced)(effect, 0, -1);

    public void MovePlaced(nint effect, Vector3 position, float turn)
    {
        *(Vector3*)(effect + Position) = position;
        *(Quaternion*)(effect + Rotation) = Quaternion.CreateFromYawPitchRoll(turn, 0, 0);
    }

    public void ScalePlaced(nint effect, Vector3 scale) => *(Vector3*)(effect + Scale) = scale;

    public void ApplyPlaced(nint effect) => ((delegate* unmanaged<nint, byte, void>)Slot(effect, ApplySlot))(effect, 1);

    // The functions themselves, not past the hooks: other plugins watch them too.
    public void RemovePlaced(nint effect) => ((delegate* unmanaged<nint, nint>)game.RemovePlaced)(effect);

    public nint CreateAttached(string path, nint from, nint to)
    {
        nint effect;
        fixed (byte* file = Encoding.UTF8.GetBytes(path + "\0"))
            effect = ((delegate* unmanaged<byte*, nint, nint, float, byte, ushort, byte, nint>)game.CreateAttached)(file, from, to, -1, 0, 0, 0);
        if (effect == 0) return 0;
        if (Slot(effect, 0) != game.RemoveAttached) throw Unexpected();
        attachedTable = *(nint*)effect;
        log.Debug("Attached effect {Address:X}: {Path}", effect, path);
        return effect;
    }

    public void RemoveAttached(nint effect) => ((delegate* unmanaged<nint, byte, nint>)game.RemoveAttached)(effect, 1);

    private static InvalidOperationException Unexpected() => new("游戏放出的特效和预期不一样，没有继续。请在「设置」里改用 VFXEditor 播放。");

    public void Dispose()
    {
        placedGone.Dispose();
        attachedGone.Dispose();
    }
}
