using System.Numerics;
using FFXIVClientStructs.FFXIV.Client.LayoutEngine;
using FFXIVClientStructs.FFXIV.Common.Component.BGCollision;
using ActorObject = FFXIVClientStructs.FFXIV.Client.Game.Object.GameObject;

namespace VfxRecorder;

// A character lifted for one effect and left there loses the floor part of the next one. Only
// said, never changed: effects made for a floating boss are played like that on purpose.
public sealed partial class Plugin
{
    private const float LookUp = 0.5f, LookDown = 1000f;

    private sealed record FloorNotice(string Path, string Text);

    private volatile FloorNotice? floorNotice;
    private bool floorFailed;

    // Framework thread, about twice a second.
    private void CheckFloor()
    {
        FloorNotice? found = null;
        try
        {
            if (pickedPreset is { } preset && client.IsLoggedIn && !ChangingArea && FloorWarning(preset) is { } text)
                found = new(preset.Path, text);
        }
        catch (Exception error)
        {
            if (!floorFailed) log.Warning(error, "Could not check the floor");
            floorFailed = true;
        }
        floorNotice = found;
    }

    private string? FloorWarning(EffectPreset preset) =>
        (preset.Parts?.Any(p => AdviceFor(p.Path).PaintsFloor) ?? AdviceFor(preset.Path).PaintsFloor) && PlayedAt(SpawnFor(preset)) is { } place
            ? FloorAdvice.Warning(true, place.Y, FloorBelow(place)) : null;

    // An effect on a character follows the model, which can be moved apart from the character.
    private unsafe Vector3? PlayedAt(PresetSpawn spawn)
    {
        var actor = spawn == PresetSpawn.Target ? targets.Target : verificationObjects.LocalPlayer;
        if (actor == null || actor.Address == 0) return null;
        if (spawn == PresetSpawn.Ground) return PlaceOf(actor.Position);
        var model = ((ActorObject*)actor.Address)->DrawObject;
        return model == null ? actor.Position : (Vector3)model->Position;
    }

    private static unsafe bool StandsInStudio()
    {
        var world = LayoutWorld.Instance();
        var layout = world == null ? null : world->ActiveLayout;
        return layout != null && layout->TerritoryTypeId == StudioTerritory;
    }

    // The studio's floor is at zero. Elsewhere the scene is asked; no answer means no notice.
    private static unsafe float? FloorBelow(Vector3 place)
    {
        if (StandsInStudio()) return 0;
        return BGCollisionModule.RaycastMaterialFilter(place + new Vector3(0, LookUp, 0), -Vector3.UnitY, out var hit, LookDown) ? hit.Point.Y : null;
    }
}
