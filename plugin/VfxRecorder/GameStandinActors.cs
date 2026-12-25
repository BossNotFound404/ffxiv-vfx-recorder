using System.Numerics;
using FFXIVClientStructs.FFXIV.Client.Game.Character;
using FFXIVClientStructs.FFXIV.Client.Game.Object;

namespace VfxRecorder;

// The calls and their order are those of Brio's actor spawning. Framework thread only.
internal sealed unsafe class GameStandinActors : IStandinActors
{
    public bool TryCreate(out uint index, out nint address)
    {
        (index, address) = (uint.MaxValue, 0);
        var manager = ClientObjectManager.Instance();
        if (manager == null) return false;
        index = manager->CreateBattleCharacter(uint.MaxValue, 0);
        if (index == uint.MaxValue) return false;
        address = (nint)manager->GetObjectByIndex((ushort)index);
        return address != 0;
    }

    public nint AddressAt(uint index)
    {
        var manager = ClientObjectManager.Instance();
        return manager == null ? 0 : (nint)manager->GetObjectByIndex((ushort)index);
    }

    public void Dress(nint address, nint source, Vector3 position, float rotation)
    {
        var actor = (Character*)address;
        actor->GameObject.SetName("Tether End");
        actor->CharacterSetup.CopyFromCharacter((Character*)source, CharacterSetupContainer.CopyFlags.WeaponHiding);
        actor->CharacterSetup.CopyFromCharacter(actor, CharacterSetupContainer.CopyFlags.None);
        actor->GameObject.DefaultPosition = position;
        actor->GameObject.Position = position;
        actor->GameObject.DefaultRotation = rotation;
        actor->GameObject.Rotation = rotation;
        actor->GameObject.TargetableStatus = 0;   // the server knows nothing of it: it cannot be selected
    }

    public bool ReadyToDraw(nint address) => ((GameObject*)address)->IsReadyToDraw();
    public void Show(nint address) => ((GameObject*)address)->EnableDraw();
    public void Fade(nint address, float opacity) => ((Character*)address)->Alpha = opacity;
    public void Delete(uint index)
    {
        var manager = ClientObjectManager.Instance();
        if (manager != null) manager->DeleteObjectByIndex((ushort)index, 0);
    }
}
