using System.Diagnostics;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Lumina.Data.Structs.Excel;
using Lumina.Excel;
using GameControl = FFXIVClientStructs.FFXIV.Client.Game.Control.Control;
using GameCameras = FFXIVClientStructs.FFXIV.Client.Game.Control.CameraManager;
using SceneCameras = FFXIVClientStructs.FFXIV.Client.Graphics.Scene.CameraManager;
using VfxObject = FFXIVClientStructs.FFXIV.Client.Graphics.Scene.VfxObject;

namespace VfxRecorder;

// M1: reads the camera, the positions and the effect while a generic take runs. Only reads: a
// failure costs the record of the shot, never the take.
public sealed partial class Plugin
{
    private Vector2 screenOrigin, screenSize;
    private readonly Dictionary<string, (string, uint)[]> effectIds = [];

    // On the draw thread, where ImGui knows its viewport.
    private void NoteViewport()
    {
        var main = ImGui.GetMainViewport();
        (screenOrigin, screenSize) = (main.Pos, main.Size);
    }

    private ShotLog? BeginShot(EffectPreset preset, string assetSha256, string gameBuild)
    {
        try
        {
            string? Version(string name) => pi.InstalledPlugins.FirstOrDefault(p => p.InternalName == name && p.IsLoaded)?.Version.ToString();
            return new ShotLog(new(preset.Path, assetSha256, preset.Spawn ?? (CanPlay ? EffectPreset.SpawnName(SpawnFor(preset)) : null), IdsOf(preset.Path), canResize && CanPlay && SpawnFor(preset) == PresetSpawn.Ground && !preset.IsSet ? DimensionsFor(preset) : null),
                new(gameBuild, client.TerritoryType, client.MapId, DisplayVersion, Version("RoundTableStudio"), Version("VFXEditor")));
        }
        catch (Exception error)
        {
            log.Warning(error, "The shot will not be described");
            return null;
        }
    }

    // Framework thread, every frame of the take.
    private void SampleShot()
    {
        if (genericTrial is not { Recording: true, Writing: false, Exporting: false, Shot: { } shot } trial) return;
        try
        {
            if (verificationObjects.LocalPlayer is not { } player || ReadCamera() is not { } camera) return;
            if (!shot.HasAnchors && screenSize.X > 0)
                shot.SetAnchors(screenSize, ShotAnchors(PlaceOf(player.Position)));
            ShotActor? end = null;
            if (linkEnds is { To.Standin: true } && standin.Alive) end = new("standin", standin.Position, player.Rotation, player.HitboxRadius);
            else if (trial.NeedsTarget && targets.Target is { } target) end = new("target", target.Position, target.Rotation, target.HitboxRadius);
            // The place it was played for: the ruler measures there, not at a character far below (R3k).
            shot.Add(Stopwatch.GetTimestamp(), camera, new("player", PlaceOf(player.Position), player.Rotation, player.HitboxRadius), end, ReadEffect(trial.EffectPath));
        }
        catch (Exception error)
        {
            trial.Shot = null;
            log.Warning(error, "Could not read the shot");
        }
    }

    private ShotAnchor[] ShotAnchors(Vector3 center)
    {
        var points = new List<ShotAnchor>();
        foreach (var offset in new Vector3[] { new(0, 0, 0), new(3, 0, 0), new(-3, 0, 0), new(0, 0, 3), new(0, 0, -3), new(6, 0, 6), new(-6, 0, -6), new(6, 0, -6), new(-6, 0, 6), new(0, 2, 0), new(2, 1, -2) })
            if (verificationGameGui.WorldToScreen(center + offset, out var screen, out bool visible) && visible)
                points.Add(new(center + offset, screen - screenOrigin));
        return points.ToArray();
    }

    private static unsafe ShotCamera? ReadCamera()
    {
        var scenes = SceneCameras.Instance();
        var scene = scenes == null ? null : scenes->CurrentCamera;
        var control = GameControl.Instance();
        if (scene == null || scene->RenderCamera == null || control == null) return null;
        var render = scene->RenderCamera;
        var games = GameCameras.Instance();
        var game = games != null && games->ActiveCameraIndex == 0 ? games->Camera : null;
        return new((Vector3)scene->Object.Position, (Vector3)scene->LookAtVector, Floats(&control->ViewProjectionMatrix), Floats(&render->ViewMatrix), Floats(&render->ProjectionMatrix),
            render->FoV, render->AspectRatio, render->NearPlane, game == null ? null : game->Distance, game == null ? null : game->DirH, game == null ? null : game->DirV);
    }

    private static unsafe float[] Floats(void* matrix) => new ReadOnlySpan<float>(matrix, 16).ToArray();

    // The effect itself, when it is one of those played from here.
    private unsafe ShotEffect? ReadEffect(string path)
    {
        if (!CanPlay || Player() is not { } editor) return null;
        var shown = editor.Spawned().Where(s => s.Path == path).Select(s => editor.EffectAddress(s.Key)).FirstOrDefault(a => a != 0);
        if (shown == 0) return null;
        var effect = (VfxObject*)shown;
        return new((Vector3)effect->Position, new(effect->Rotation.X, effect->Rotation.Y, effect->Rotation.Z, effect->Rotation.W), (Vector3)effect->Scale);
    }

    // The game's own numbers for an effect. Several rows can use one file: the path is what identifies it.
    private (string Sheet, uint Row)[] IdsOf(string path)
    {
        if (effectIds.TryGetValue(path, out var known)) return known;
        string? sheet = path.StartsWith("vfx/omen/eff/", StringComparison.Ordinal) ? "Omen" : path.StartsWith("vfx/lockon/eff/", StringComparison.Ordinal) ? "Lockon" :
            path.StartsWith("vfx/channeling/eff/", StringComparison.Ordinal) ? "Channeling" : null;
        var found = new List<(string, uint)>();
        if (sheet != null)
        {
            string name = Path.GetFileNameWithoutExtension(path);
            var rows = presetData.Excel.GetSheet<RawRow>(Lumina.Data.Language.None, sheet);
            int[] texts = Enumerable.Range(0, rows.Columns.Count).Where(c => rows.Columns[c].Type == ExcelColumnDataType.String).ToArray();
            foreach (var row in rows)
                if (texts.Any(c => row.ReadStringColumn(c).ExtractText() == name)) found.Add((sheet, row.RowId));
        }
        return effectIds[path] = found.ToArray();
    }
}
