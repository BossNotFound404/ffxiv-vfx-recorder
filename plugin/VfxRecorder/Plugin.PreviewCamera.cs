using System.Numerics;
using System.Reflection;
using Dalamud.Bindings.ImGui;
using GameCamera = FFXIVClientStructs.FFXIV.Client.Game.Camera;
using GameControl = FFXIVClientStructs.FFXIV.Client.Game.Control.Control;
using GameCameras = FFXIVClientStructs.FFXIV.Client.Game.Control.CameraManager;

namespace VfxRecorder;

// R3c: remembers the view of the last playback of each effect, and puts it back for a batch.
public sealed partial class Plugin
{
    // Cammy's free camera keeps its place in a private field, which its own saved positions write too.
    // Only for the version this was checked with.
    private static readonly Guid CammyModule = new("c5e1ec35-d159-42f4-b569-4be32745f145");
    private object? cammyCommand;
    private Func<bool>? cammyFree;
    private FieldInfo? cammyPosition;

    private PreviewCameras? previewCameras;
    private readonly PreviewTracker previewTracker = new();
    private string? previewPath;
    private int previewPlayback;
    private long previewReadTicks;
    private string previewCameraNotice = "";

    // R3k: a batch puts an effect at the height it was tried at, without moving the character.
    private float batchLift;
    private Vector3 PlaceOf(Vector3 player) => BatchActive ? player with { Y = player.Y + batchLift } : player;

    private void FindCammy()
    {
        if (!commands.Commands.TryGetValue("/cammy", out var active)) { (cammyCommand, cammyFree, cammyPosition) = (null, null, null); return; }
        if (ReferenceEquals(active, cammyCommand)) return;
        (cammyCommand, cammyFree, cammyPosition) = (active, null, null);
        var assembly = active.Handler.Method.Module.Assembly;
        if (assembly.GetName().Name != "Cammy" || assembly.ManifestModule.ModuleVersionId != CammyModule ||
            pi.GetPlugin(assembly) is not { InternalName: "Cammy", IsLoaded: true }) return;
        var type = assembly.GetType("Cammy.FreeCam");
        var position = type?.GetField("position", BindingFlags.NonPublic | BindingFlags.Static);
        var free = type?.GetProperty("Enabled", BindingFlags.Public | BindingFlags.Static)?.GetMethod?.CreateDelegate<Func<bool>>();
        if (position?.FieldType == typeof(Vector3) && free != null) (cammyFree, cammyPosition) = (free, position);
    }

    // Where the free camera is: the studio's own, else Cammy's. Both give the game the same number, so a
    // place kept with one holds for the other. Null when none is on.
    private Vector3? FreePlace()
    {
        if (StudioCamera() is { } studio) return studio;
        FindCammy();
        try { return cammyFree?.Invoke() == true ? (Vector3)cammyPosition!.GetValue(null)! : null; }
        catch (TypeInitializationException) { return null; }
    }

    private void PutFreePlace(Vector3 place)
    {
        if (StudioCamera() == null) cammyPosition!.SetValue(null, place);
        else if (!studioMoveCamera.HasFunction || !studioMoveCamera.InvokeFunc(place))
            throw new InvalidOperationException("绿幕没有移动自由镜头。请更新绿幕，或重新打开自由镜头再试。");
    }

    private bool FreeCamera() => FreePlace() != null;

    private Vector3? StudioCamera()
    {
        try { return studioFreeCamera.HasFunction && studioFreeCamera.InvokeFunc() is { On: true } on ? on.Place : null; }
        catch (Exception) { return null; }
    }

    // A studio from before it could be told where to go.
    private bool StudioCameraFixed() => StudioCamera() != null && !studioMoveCamera.HasFunction;

    private static unsafe GameCamera* WorldCamera()
    {
        if (GameControl.Instance() == null) return null;
        var manager = GameCameras.Instance();
        return manager == null || manager->ActiveCameraIndex != 0 || manager->Camera == null || manager->Camera->ZoomMode != FFXIVClientStructs.FFXIV.Client.Game.CameraZoomMode.ThirdPerson
            ? null : manager->Camera;
    }

    // Framework thread. Null with a reason when this view could not be put back later.
    private unsafe CameraView? ReadView(out string problem)
    {
        problem = "";
        if (StudioCameraFixed())
        {
            problem = "这个版本的绿幕还不能配合记机位，已有的记录不变。请更新绿幕，或在绿幕里改用 Cammy 的自由镜头。";
            return null;
        }
        var camera = WorldCamera();
        if (camera == null || verificationObjects.LocalPlayer is not { } player || ReadCamera() is not { } seen || screenSize.X <= 0)
        {
            problem = "现在的镜头读不到，请用普通第三人称或自由镜头。";
            return null;
        }
        VerifyScene scene;
        try { scene = ReadVerifyScene(); }
        catch (InvalidOperationException) { problem = "角色不在画面里，机位没有记下。"; return null; }
        var place = FreePlace();
        bool free = place != null;
        var view = CameraView.Take(free, place ?? seen.Position, camera->DirH, camera->DirV, camera->FoV, camera->Distance,
            Vector3.Distance(seen.Position, player.Position), player.Position, player.Rotation, (int)screenSize.X, (int)screenSize.Y,
            scene.Anchors.Select(a => (a.World, a.Screen - screenOrigin)), DateTime.Now);
        if (view.Valid) return view;
        problem = "现在的镜头数值不正常，机位没有记下。";
        return null;
    }

    private static unsafe CameraLimits? ReadCameraLimits() => WorldCamera() is var camera && camera != null
        ? new(camera->MinFoV, camera->MaxFoV, camera->DirVMin, camera->DirVMax) : null;

    // Not given back yet: the camera they belong to is not in use right now.
    private (bool Free, CameraLimits Limits)? heldLimits;

    private unsafe void ReleaseLimits()
    {
        if (heldLimits is not { } held) return;
        var camera = WorldCamera();
        var when = CameraLimits.When(held.Free, camera == null ? null : FreeCamera());
        if (when == CameraLimits.Return.Later) return;
        heldLimits = null;
        if (when == CameraLimits.Return.Never) return;
        (camera->MinFoV, camera->MaxFoV) = (held.Limits.FoVMinimum, held.Limits.FoVMaximum);
        (camera->DirVMin, camera->DirVMax) = (held.Limits.DirVMinimum, held.Limits.DirVMaximum);
    }

    // Framework thread. The picture shows it a few frames later: see ViewError.
    private unsafe void PutView(CameraView view, CameraPose? corrected = null, bool placeOnly = false)
    {
        var camera = WorldCamera();
        if (camera == null || verificationObjects.LocalPlayer is not { } player) throw new InvalidOperationException("现在的镜头不能控制，请切回普通第三人称或自由镜头。");
        if (view.Free != FreeCamera())
            throw new InvalidOperationException(view.Free ? "这个机位是在自由镜头里记的，请打开自由镜头。" : "这个机位是在普通镜头里记的，请关掉自由镜头。");
        if (placeOnly && view.Free) { PutFreePlace(corrected!.Value.Position); return; }
        // The limits hold the angle, as Cammy and the studio do; at the end the first ones come back (ReleaseLimits).
        var pose = corrected ?? view.Pose(PlaceOf(player.Position), player.Rotation);
        (camera->MinFoV, camera->MaxFoV) = (pose.FoV, pose.FoV);
        camera->FoV = pose.FoV;
        if (pose.DirV < camera->DirVMin) camera->DirVMin = pose.DirV;
        if (pose.DirV > camera->DirVMax) camera->DirVMax = pose.DirV;
        camera->DirV = pose.DirV;
        camera->DirH = pose.DirH;
        if (view.Free) PutFreePlace(pose.Position);
        else camera->Distance = Math.Clamp(view.Distance, camera->MinDistance, camera->MaxDistance);
    }

    // A key can move the free camera a little without the picture around the character showing it.
    private bool FreeCameraAt(Vector3 place) => FreePlace() is { } now && Vector3.Distance(now, place) <= 0.05f;

    private static CameraPose? DrawnPose() => ReadCamera() is { } seen ? CameraPose.Drawn(seen.Position, seen.View, seen.FoV) : null;

    // Everything that could move the picture, for the log.
    private unsafe string DescribeCamera()
    {
        var camera = WorldCamera();
        if (camera == null || verificationObjects.LocalPlayer is not { } player) return "no camera";
        return FormattableString.Invariant($"drawn {DrawnPose()} | fields H {camera->DirH:0.#####} V {camera->DirV:0.#####} [{camera->DirVMin:0.####}, {camera->DirVMax:0.####}] FoV {camera->FoV:0.#####} [{camera->MinFoV:0.####}, {camera->MaxFoV:0.####}] distance {camera->Distance:0.###}/{camera->InterpDistance:0.###} input {camera->InputDeltaH:0.#####} {camera->InputDeltaV:0.#####} {camera->InputDeltaHAdjusted:0.#####} {camera->InputDeltaVAdjusted:0.#####} tilt {camera->TiltOffset:0.####} | free {FreePlace()} | player {player.Position} {player.Rotation:0.#####}");
    }

    private float? ViewError(CameraView view) => verificationObjects.LocalPlayer is not { } player || screenSize.X <= 0 ? null
        : view.Error(PlaceOf(player.Position), player.Rotation, (int)screenSize.X, (int)screenSize.Y,
            point => verificationGameGui.WorldToScreen(point, out var screen, out _) ? screen - screenOrigin : null);

    // Called for every playback the user starts, not for its rounds.
    private void NotePreview(string? path)
    {
        previewPath = path;
        if (path != null) previewPlayback++;
    }

    // Framework thread, after the playback.
    private void UpdatePreviewCamera()
    {
        if (previewCameras == null) return;
        if (BatchActive) { previewTracker.Reset(); previewPath = null; return; }
        // Its own last round, not whatever else is still on screen: the view would be kept for the wrong effect.
        if (previewPath != null && loopPath != previewPath && lastSpawns.Count == 0) previewPath = null;
        if (previewPath != null && Environment.TickCount64 - previewReadTicks < 100) return;
        previewReadTicks = Environment.TickCount64;
        try
        {
            CameraView? view = null;
            if (previewPath != null)
            {
                view = SceneReady() ? ReadView(out previewCameraNotice) : null;
            }
            if (previewTracker.Observe(previewPlayback, previewPath, view, Environment.TickCount64) is { } save) previewCameras.Set(save.Path, save.View);
        }
        catch (Exception error)
        {
            previewCameraNotice = "机位没有保存。" + error.GetBaseException().Message;
            log.Warning(error, "Could not keep the view of a preview");
        }
    }

    private void DrawPreviewCamera(EffectPreset preset)
    {
        if (previewCameras is not { } cameras) return;
        if (cameras.Notice is { } notice) WrappedPresetText(notice);
        bool playing = previewPath == preset.Path;
        if (cameras.Of(preset.Path) is { } view)
        {
            WrappedPresetText(FormattableString.Invariant($"机位：画面约 {view.Coverage}，每米 {view.PixelsPerMetre:0} 像素；") +
                FormattableString.Invariant($"{(view.Free ? "自由镜头" : "普通镜头")}，离特效 {view.Reach:0} 米，{(view.Ground is { } ground ? FormattableString.Invariant($"高度 {ground:0.#}，") : "没有记高度（旧记录，按开始时角色的高度录），")}{view.Taken:MM-dd HH:mm} 记下。"));
            ImGui.SameLine();
            if (ImGui.SmallButton("清除机位"))
            {
                try { cameras.Set(preset.Path, null); } catch (Exception error) { previewCameraNotice = "无法清除。" + error.Message; }
            }
            if (view.Reach > 100) WrappedPresetText("镜头离得很远，有些特效可能不显示。建议离近一些，用绿幕的焦距调大小。");
        }
        else ImGui.TextDisabled("还没有机位。播放时会自动记下镜头。");
        if (playing && previewCameraNotice.Length > 0) WrappedPresetText(previewCameraNotice);
        else if (playing) ImGui.TextDisabled("正在播放：镜头停下就会更新，以最后一次为准。");
    }
}
