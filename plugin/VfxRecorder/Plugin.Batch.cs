using System.Collections.Concurrent;
using System.Numerics;
using System.Text.RegularExpressions;
using Dalamud.Bindings.ImGui;
using RoundTableStudio;

namespace VfxRecorder;

// R3: records a list of presets by itself, with the same steps, settings and default draws as by
// hand. BatchQueue decides what comes next; this file does it in the game and draws the tab.
public sealed partial class Plugin
{
    private const long BatchDiskReserve = 20L << 30;   // a large set leaves several GB before it is packed
    private const long BatchClearMs = 800, BatchPlayWaitMs = 2500;
    private const int BatchPlayTries = 3;
    private const int BatchShowTries = 5;   // including the first play; for the samples, and again for the take

    private sealed record BatchScene(VerifyScene View, Vector3 Position, float Rotation);

    private volatile BatchQueue? batch;
    private volatile Action? batchAction;   // from the panel, done on the framework thread
    private BatchScene? batchScene;
    // Where the camera was at the start: for effects without a view of their own, and for the end.
    private (CameraView View, CameraLimits Limits)? batchCamera;
    private BatchHeight? batchHeight;
    private bool batchAims, batchUsesViews = true;
    private string batchNotice = "", batchGroup = PresetLibrary.DefaultGroup;
    private string? batchRestore;           // what was selected before
    private readonly HashSet<string> batchPicked = [];
    private readonly Dictionary<EffectPreset, string?> batchProblems = [];
    private volatile ConcurrentDictionary<string, (long At, HashSet<string> Names)> batchRecorded = [];

    private bool BatchActive => batch is { Finished: false };

    private void UpdateBatch()
    {
        ReleaseLimits();
        if (Interlocked.Exchange(ref batchAction, null) is { } action)
        {
            batchNotice = "";
            try { action(); }
            catch (Exception error) { batchNotice = VerifyFailure(error); }
        }
        if (batch is not { Finished: false } queue) return;
        string? before = queue.Paused;
        try { queue.Update(); }
        catch (Exception error)
        {
            log.Error(error, "Batch recording failed");
            queue.Stop();
        }
        if (queue.Paused is { } paused && before == null) log.Information("Batch recording paused: {Reason}", paused);
        if (!queue.Finished) return;
        foreach (var item in queue.Items) log.Information("Batch recording: {Name} {Status} {Note}", item.Name, item.Status, item.Note);
        batchRecorded = [];
        PutBackAfterBatch();
        if (ReferenceEquals(queue, oneTake)) (batch, batchBefore) = (batchBefore, null);   // the batch page keeps its own result
        if (batchRestore is { } restore && presetLibrary is { } library && library.Presets.FirstOrDefault(p => p.Path == restore) is { } last)
            PickPreset(library, last.Group, last);
        batchRestore = null;
    }

    // The character and the camera as the batch found them. Framework thread; also when the plugin is unloaded in between.
    private void PutBackAfterBatch()
    {
        batchLift = 0;
        // Before the camera, which goes by the character.
        if (batchHeight is { } height && verificationObjects.LocalPlayer is { } player && height.Away(player.Position.Y) && !MoveCharacter(height.Home))
            batchNotice = FormattableString.Invariant($"角色没有放回开始时的高度 {height.Home:0.##}，请在绿幕里用「调整站位」调回去。");
        batchHeight = null;
        if (batchAims && batchCamera is { } first)
        {
            // Older limits still held belong to a camera that has been in use since before this batch.
            heldLimits ??= (first.View.Free, first.Limits);
            try { PutView(first.View); }
            catch (Exception error) { batchNotice += "镜头没有放回开始时的位置。" + error.GetBaseException().Message; }
            ReleaseLimits();
        }
        batchCamera = null;
    }

    private bool MoveCharacter(float height)
    {
        bool moved = false;
        try { moved = studioCharacterHeight.HasFunction && studioCharacterHeight.InvokeFunc(height); }
        catch (Exception error) { log.Warning(error, "The studio did not move the character"); }
        log.Information("Batch character height {Height}: {Moved}", height, moved);
        return moved;
    }

    private bool CanLift(string path, CameraView view) => view.Free && canArrange &&
        presetLibrary?.Presets.FirstOrDefault(p => p.Path == path) is { } preset && SpawnFor(preset) == PresetSpawn.Ground;

    private void StartBatch(IEnumerable<EffectPreset> presets, bool ownViews)
    {
        if (!CanBegin()) throw new InvalidOperationException(StudioFault ?? "请等当前操作和切场结束，再开始批量录制。");
        if (!CanPlay) throw new InvalidOperationException(playError ?? "现在不能播放特效，无法批量录制。");
        var items = presets.Where(p => BatchProblem(p) == null).Select(p => new BatchItem(p.Path, p.Name, p.Group)).ToArray();
        if (items.Length == 0) throw new InvalidOperationException("请至少勾选一个可以录的预设。");
        var scene = ReadBatchScene();
        var own = ownViews ? items.Select(i => (i.Name, View: previewCameras?.Of(i.Path))).Where(i => i.View != null).ToArray() : [];
        (batchAims, batchCamera, batchLift) = (false, null, 0);
        if (own.Length > 0)
        {
            var now = ReadView(out string problem) ?? throw new InvalidOperationException(problem);
            if (own.Where(i => i.View!.Free != now.Free).Select(i => i.Name).ToArray() is { Length: > 0 } other)
                throw new InvalidOperationException((now.Free ? "这些特效的机位是在普通镜头里记的，现在开着自由镜头：" : "这些特效的机位是在自由镜头里记的，请先打开自由镜头：") +
                    string.Join("、", other.Take(5)) + (other.Length > 5 ? $" 等 {other.Length} 个" : "") + "。也可以重新试播，或取消「用各自记下的机位」。");
            // What is placed in the scene, seen by the free camera, is put at its height. For the rest the studio moves
            // the character: moving it to where it is tells whether it can.
            if (items.Where(i => previewCameras?.Of(i.Path) is { } view && view.Lift(scene.Position.Y) != 0 && !CanLift(i.Path, view))
                .Select(i => FormattableString.Invariant($"{i.Name}（高度 {previewCameras!.Of(i.Path)!.Ground:0.#}）")).ToArray() is { Length: > 0 } high && !MoveCharacter(scene.Position.Y))
                throw new InvalidOperationException("这些特效试播时角色的高度和现在不一样，绿幕没有响应，不能自动调整（需要第 14 版以上，并在棚里）。请先把角色调到那个高度：" + string.Join("、", high.Take(5)) +
                    (high.Length > 5 ? $" 等 {high.Length} 个" : "") + "。用自由镜头试播的「脚下」特效不受这个限制。");
            (batchAims, batchCamera) = (true, (now, ReadCameraLimits() ?? throw new InvalidOperationException("读不到镜头的焦距。")));
        }
        batchScene = scene;
        batchHeight = new(scene.Position.Y);
        batchRestore = pickedPreset?.Path;
        batch = new BatchQueue(new BatchHost(this), items);
    }

    private BatchScene ReadBatchScene()
    {
        var view = ReadVerifyScene();
        var player = verificationObjects.LocalPlayer!;   // ReadVerifyScene needs it too
        return new(view, player.Position, player.Rotation);
    }

    // Why a preset cannot be recorded without somebody there.
    private string? BatchProblem(EffectPreset preset)
    {
        if (preset.IsSet && preset.Parts != null && editorSeen && playError == null && !canArrange) return "这个版本的 VFXEditor 不能摆放部件";
        if (batchProblems.TryGetValue(preset, out var known)) return known;
        string? problem = null;
        if (preset.IsSet)
        {
            if (preset.Parts is not { } parts) problem = "部件信息丢失，请重新导入";
            else if (parts.Any(p => !presetData.FileExists(p.Path))) problem = "游戏里缺少其中的部件";
        }
        else if (!presetData.FileExists(preset.Path)) problem = "游戏里没有这个文件";
        else problem = SpawnFor(preset) switch
        {
            PresetSpawn.Link => "连线需要目标或替身，请单独录",
            PresetSpawn.Target => "要挂在目标身上，请单独录",
            _ => null,
        };
        return batchProblems[preset] = problem;
    }

    // Everything the queue asks for, on the framework thread.
    private sealed class BatchHost(Plugin plugin) : IBatchHost
    {
        private Guid? verifiedBefore;
        private int plays, replays, retakes;
        private long at;
        private bool started, ended, cut, aimed;
        private GenericOutput? earlier;
        private CameraAim? aim;
        private long aimLogged;
        private int aimSamples;
        private string? stopped, floor;
        private Task<GenericSequence.Plan>? planning;

        private const string FreeCameraKeys = "请点一下游戏画面，按一下空格（上升键）再松开，看到镜头不再移动后点「继续」。机位不用重新记。";

        public long Now => Environment.TickCount64;

        public bool Idle => !plugin.WorkBusy() && plugin.verifyAfterStop == null && plugin.verificationLookup == null && plugin.playRequest == null &&
            plugin.autoPlay == null && Volatile.Read(ref plugin.genericStart) == 0;

        public bool Recorded => plugin.genericTrial is { Writing: true } or { Exporting: true };

        private bool ScreenClear => plugin.playRequest == null && !plugin.Looping && plugin.ownSpawns.Count == 0;

        public string? SceneProblem()
        {
            if (!plugin.CanPlay) return plugin.playError ?? "现在不能播放特效。";
            if (plugin.batchAims && (plugin.StudioCameraFixed() || plugin.FreeCamera() != plugin.batchCamera?.View.Free)) return "自由镜头被打开或关掉了，已暂停，正在录的这个会重新录。请恢复成开始时那样再继续。";
            // Until the camera has been placed for this effect, only the place counts.
            if (plugin.batchScene is not { } scene || plugin.verificationObjects.LocalPlayer is not { } player ||
                !plugin.VerifySceneStillMatches(scene.View, aimed || !plugin.batchAims))
                return plugin.batchAims ? "录制中镜头动了，或场地变了，已暂停，正在录的这个会重新录。" : "机位或场地和开始时不一样了，已暂停，正在录的这个会重新录。";
            if (aimed && aim is { } held && plugin.batchCamera?.View.Free == true && !plugin.FreeCameraAt(held.Command.Position))
                return "自由镜头被移动了，已暂停，正在录的这个会重新录。" + FreeCameraKeys;
            return Vector3.Distance(player.Position, scene.Position) > 0.05f || Math.Abs(MathF.IEEERemainder(player.Rotation - scene.Rotation, MathF.Tau)) > 0.03f
                ? "角色移动或转向了，已暂停，正在录的这个会重新录。" : null;
        }

        public string? SpaceProblem()
        {
            try
            {
                string captures = FanSequenceBridge.CurrentSession().Directory, library = RecordingLabel.LibraryFolder(captures, plugin.shortcutSettings.LibraryFolder);
                if (plugin.shortcutSettings.LibraryFolder.Length > 0) RecordingLabel.RequireWritable(library);
                foreach (string root in new[] { captures, library }.Select(f => Path.GetPathRoot(Path.GetFullPath(f))!).Distinct(StringComparer.OrdinalIgnoreCase))
                {
                    var drive = new DriveInfo(root);
                    if (drive.AvailableFreeSpace < BatchDiskReserve)
                        return $"{drive.Name} 只剩 {GenericSequence.Megabytes(drive.AvailableFreeSpace)}，不够再录一个（至少留 20 GB）。请腾出空间后继续。";
                }
            }
            catch (Exception error) { return "无法确认采集目录。" + ShortBurstFailure(error); }
            return plugin.MemoryWarning();
        }

        public void Begin(BatchStep step, BatchItem item)
        {
            at = Now;
            switch (step)
            {
                case BatchStep.Select:
                    var library = plugin.presetLibrary ?? throw new InvalidOperationException("预设库没有打开。");
                    var preset = library.Presets.FirstOrDefault(p => p.Path == item.Path) ?? throw new InvalidOperationException("预设库里已经没有这个预设。");
                    (stopped, cut, started, ended, aimed) = (null, false, false, false, false);
                    replays = retakes = 0;
                    Stand(item);
                    library.Select(preset.Path);
                    plugin.SyncPresetSelection(library, preset.Group);
                    Interlocked.Exchange(ref plugin.verificationRefresh, 1);
                    break;
                case BatchStep.Clear:
                    StopPlayback();
                    break;
                case BatchStep.Aim:
                    aim = null;
                    if (plugin.batchAims) Aim(item);
                    break;
                case BatchStep.Verify:
                    verifiedBefore = plugin.verificationTarget?.Last?.RunId;
                    plays = 0;
                    plugin.verificationNotice = "";
                    plugin.StartVerification(item.Path);
                    break;
                case BatchStep.Plan:
                    var target = plugin.verificationTarget!;
                    planning = Task.Run(() => GenericSequence.Collect(target.Report(target.Last!.RunId), target.Session));
                    break;
                case BatchStep.Record:
                    floor = plugin.FloorWarning(plugin.pickedPreset!)?.TrimEnd('。');
                    (stopped, cut, started, ended) = (null, false, false, false);
                    earlier = plugin.genericOutput;
                    StopPlayback();
                    break;
            }
        }

        public BatchPoll Poll(BatchStep step, BatchItem item) => step switch
        {
            BatchStep.Select => PollSelect(item),
            BatchStep.Clear => ScreenClear && Now - at >= BatchClearMs ? BatchPoll.Finished : BatchPoll.Waiting,
            BatchStep.Aim => PollAim(item),
            BatchStep.Verify => PollVerify(item),
            BatchStep.Plan => PollPlan(item),
            BatchStep.Record => PollRecord(item),
            _ => PollExport(item),
        };

        private BatchPoll PollSelect(BatchItem item)
        {
            if (Volatile.Read(ref plugin.verificationRefresh) != 0 || plugin.verificationLookup != null || plugin.verificationLookupPath != item.Path) return BatchPoll.Waiting;
            return plugin.verificationTarget?.Path == item.Path ? BatchPoll.Finished
                : BatchPoll.Failed(plugin.verificationNotice.Length > 0 ? plugin.verificationNotice : "读取不到这个预设。");
        }

        private CameraView ViewOf(BatchItem item) => plugin.previewCameras?.Of(item.Path) ?? plugin.batchCamera!.Value.View;

        // The next effect at the height it was tried at. Nothing plays or records yet.
        private void Stand(BatchItem item)
        {
            plugin.batchLift = 0;
            if (!plugin.batchAims || plugin.batchHeight is not { } height || plugin.batchScene is not { } scene) return;
            var view = plugin.previewCameras?.Of(item.Path);
            var (stand, lift) = height.For(view, view != null && plugin.CanLift(item.Path, view));
            if (Math.Abs(stand - scene.Position.Y) > 0.001f)
            {
                if (!plugin.MoveCharacter(stand)) throw new InvalidOperationException(FormattableString.Invariant($"绿幕没有把角色调到试播时的高度 {stand:0.##}。"));
                height.Put(stand);
                plugin.batchScene = scene with { Position = scene.Position with { Y = stand } };
            }
            plugin.batchLift = lift;
        }

        private void Aim(BatchItem item)
        {
            var view = ViewOf(item);
            var player = plugin.verificationObjects.LocalPlayer ?? throw new InvalidOperationException("读取不到当前角色。");
            aim = new(view.Pose(plugin.PlaceOf(player.Position), player.Rotation), view.Free, Now);
            aimLogged = 0;
            plugin.PutView(view);
            plugin.log.Information("Batch camera for {Name}: wrote {Pose}, effect {Lift} m above the character", item.Name, aim.Command.ToString(), plugin.batchLift);
        }

        private BatchPoll PollAim(BatchItem item)
        {
            if (!plugin.batchAims || aim == null) return BatchPoll.Finished;
            var view = ViewOf(item);
            float? error = plugin.ViewError(view);
            var result = aim.Look(error, DrawnPose(), Now);
            // The first effects also show how the picture moves in between.
            if (result != CameraAim.Result.Wait || error > CameraView.PixelTolerance && Now - aimLogged >= 100 && aimSamples++ < 60)
            {
                aimLogged = Now;
                plugin.log.Information("Batch camera for {Name}: {Result}, {Error} px off, {State}", item.Name, result, error ?? float.NaN, plugin.DescribeCamera());
            }
            switch (result)
            {
                case CameraAim.Result.Write:
                    plugin.PutView(view, aim.Command, placeOnly: aim.PlaceOnly);
                    plugin.log.Information("Batch camera for {Name}: wrote {Pose}", item.Name, aim.Command.ToString());
                    return BatchPoll.Waiting;
                case CameraAim.Result.Done:
                    plugin.batchScene = plugin.batchScene! with { View = plugin.ReadVerifyScene() };
                    aimed = true;
                    return BatchPoll.Finished;
                case CameraAim.Result.Moving:
                    return BatchPoll.Interrupted((aim.Rise > 0 ? "自由镜头一直在自己往上移动，像是上升键按住了或卡住了。" : "自由镜头一直在自己移动，像是有移动键按住了或卡住了。") + FreeCameraKeys);
                case CameraAim.Result.Failed:
                    return BatchPoll.Failed("镜头没有摆到记下的机位" + (error is { } off ? FormattableString.Invariant($"，差 {off:0.#} 像素") : "，角色不在画面里") + "。请重新试播，记一次机位。");
                default: return BatchPoll.Waiting;
            }
        }

        private BatchPoll PollVerify(BatchItem item)
        {
            if (Volatile.Read(ref plugin.verificationStartPath) != null || plugin.verifyAfterStop != null) return BatchPoll.Waiting;
            if (plugin.verificationRun is { } run)
            {
                if (run.Phase == VerifyPhase.AwaitPlayback && run.StopReason.Length == 0 && !run.StartPlaying.Task.IsCompleted &&
                    plugin.verifyPlaybackAt == 0 && plugin.playRequest == null)
                {
                    if (plays++ < BatchPlayTries) plugin.StartVerificationPlayback(plugin.pickedPreset!);
                    else StopVerification(run, "没有播放出来。" + plugin.playNotice);
                }
                return BatchPoll.Waiting;
            }
            if (plugin.verificationNotice.Length > 0) return BatchPoll.Failed(plugin.verificationNotice);
            return plugin.verificationTarget is { Last: { } last } target && target.Path == item.Path && last.RunId != verifiedBefore
                ? BatchPoll.Finished : BatchPoll.Failed("验证没有完成。");
        }

        // Some effects come up only now and then: what helps by hand is to stop and play again.
        private bool Again(BatchItem item, string where, ref int count)
        {
            plugin.log.Information("Batch effect not shown: {Path}, {Where}, play {Play} of {Tries}", item.Path, where, count + 1, BatchShowTries);
            if (count + 1 >= BatchShowTries) return false;
            count++;
            return true;
        }

        private BatchPoll PollPlan(BatchItem item)
        {
            if (planning is not { IsCompleted: true } done) return BatchPoll.Waiting;
            planning = null;
            GenericSequence.Plan plan;
            try { plan = done.GetAwaiter().GetResult(); }
            catch (GenericSequence.NotShownException) when (Again(item, "verification", ref replays))
            {
                aimed = false;   // the camera is placed anew
                return BatchPoll.Replay;
            }
            catch (GenericSequence.NotShownException error)
            {
                return BatchPoll.Failed($"自动播放了 {BatchShowTries} 次，每次都没有显示出来。" + error.Message[(error.Message.IndexOf('。') + 1)..]);
            }
            catch (Exception error) { return BatchPoll.Failed(ShortBurstFailure(error)); }
            // Nobody is there to choose: what does not fit is not recorded with parts missing.
            if (plan.DefaultOverflowNotice is { } overflow) return BatchPoll.Failed(overflow);
            string[] keys = plan.Defaults();
            if (keys.Length == 0) return BatchPoll.Failed("没有找到可以录的绘制。它可能不在画面里、太小，或在棚里显示不出来。");
            plugin.genericPlan = (plugin.verificationTarget!.Last!.RunId, plan);
            plugin.genericChecked = keys.ToHashSet();
            return BatchPoll.Finished;
        }

        private BatchPoll PollRecord(BatchItem item)
        {
            if (!started)
            {
                if (!ScreenClear || Now - at < BatchClearMs) return BatchPoll.Waiting;
                started = true;
                plugin.autoPlayed = false;
                plugin.genericNotice = "";
                plugin.genericNotShown = false;
                Interlocked.Exchange(ref plugin.genericStart, 1);
                return BatchPoll.Waiting;
            }
            if (Volatile.Read(ref plugin.genericStart) != 0) return BatchPoll.Waiting;
            if (plugin.genericTrial is not { } trial)
                // The game stood still for the whole export: it is done already.
                return plugin.genericOutput is { } output && !ReferenceEquals(output, earlier) ? BatchPoll.Finished
                    : stopped == null && plugin.genericNotShown
                    // The samples showed what to record, and that does not change between plays: only the take again.
                    ? Again(item, "recording", ref retakes) ? BatchPoll.Redo : BatchPoll.Failed($"验证时有，但连录 {BatchShowTries} 次都没有录到它。请稍后再录。")
                    : BatchPoll.Failed(stopped ?? (plugin.genericNotice.Length > 0 ? plugin.genericNotice : "录制没有开始。"));
            if (Recorded && !ended)
            {
                // Now, not when it has been written: by then the effect is gone in any case.
                ended = true;
                cut = plugin.ownSpawns.Count > 0 && !trial.SaveRequested;   // stopped by hand: as long as was wanted
                StopPlayback();
            }
            if (trial.Exporting) return BatchPoll.Finished;
            if (stopped == null && trial.Recording && !plugin.autoPlayed && trial.Clock.ElapsedMilliseconds > BatchPlayWaitMs)
            {
                stopped = "录制时没有播放出来。" + plugin.playNotice;
                Interlocked.Exchange(ref plugin.genericCancel, 1);
            }
            return BatchPoll.Waiting;
        }

        private BatchPoll PollExport(BatchItem item)
        {
            aimed = false;   // free to look around, and the next effect has its own view
            if (plugin.genericTrial != null) return BatchPoll.Waiting;
            if (plugin.genericOutput is not { } output || output.RunId != plugin.verificationTarget?.Last?.RunId)
                return BatchPoll.Failed(plugin.genericNotice.Length > 0 ? plugin.genericNotice : "导出没有完成。");
            item.Folder = output.Folder;
            var notes = new List<string>();
            if (output.Mismatch.Length > 0) notes.Add($"灰底自检有 {output.Mismatch.Length} 帧不符，请仔细看");
            if (replays + retakes > 0) notes.Add($"有 {replays + retakes} 次播放没有显示，自动重放后录成");
            if (floor != null) notes.Add(floor);
            if (cut) notes.Add("录到最长秒数时还在播放：特效本来就会停在这个画面时可以不管，会自己消失的，结尾可能没录到");
            if (plugin.genericPlan?.Plan.LightNotice != null) notes.Add("它照在地面上的光没有录进来");
            if (GenericSequence.FramingNote(output.Folder, output.Preview) is { } framing) notes.Add(framing);
            if (output.VideoNote is { Length: > 0 } video) notes.Add(video.TrimEnd('。'));
            item.Note = string.Join("；", notes);
            return BatchPoll.Finished;
        }

        public void Abort(BatchStep step)
        {
            aimed = false;
            plugin.batchLift = 0;
            plugin.verifyAfterStop = null;
            Interlocked.Exchange(ref plugin.verificationStartPath, null);
            Interlocked.Exchange(ref plugin.genericStart, 0);
            plugin.autoPlay = null;
            if (plugin.verificationRun is { } run) StopVerification(run, "批量录制中断了这次验证。");
            if (plugin.genericTrial is { Exporting: false }) Interlocked.Exchange(ref plugin.genericCancel, 1);
            StopPlayback();
        }

        private void StopPlayback()
        {
            plugin.verificationLooping = false;
            plugin.playRequest = new(PlayAction.Stop, "", PresetSpawn.Ground);
        }
    }

    private static string BatchStepLabel(BatchStep step) => step switch
    {
        BatchStep.Select or BatchStep.Clear => "准备", BatchStep.Aim => "摆镜头", BatchStep.Verify => "验证", BatchStep.Plan => "整理验证结果", BatchStep.Record => "录制", BatchStep.Export => "导出", _ => "准备下一个",
    };

    private void DrawBatch()
    {
        if (batch is { } queue) { DrawBatchRun(queue); return; }
        if (presetLibrary is not { } library) { WrappedPresetText(presetNotice); return; }
        WrappedPresetText("先试播，调好镜头，再决定勾不勾。每个特效会记住最后一次播放时的镜头，批量录制时自动摆回去。");
        WrappedPresetText("开始后不要动镜头和角色。角色的高度也会记下：下半部分会被地面挡住的，把角色抬高再试播，录制时会自动回到那个高度。有地面贴花的在高度 0 试播。没有记过机位的，用开始时的镜头。");
        if (!library.Groups.Contains(batchGroup)) batchGroup = library.Groups[0];
        ImGui.SetNextItemWidth(260);
        if (ImGui.BeginCombo("分组###batchGroup", VisiblePresetLabel(batchGroup)))
        {
            foreach (string group in library.Groups)
                if (ImGui.Selectable(VisiblePresetLabel(group) + "###b" + group, group == batchGroup)) batchGroup = group;
            ImGui.EndCombo();
        }
        var shown = library.Presets.Where(p => p.Group == batchGroup).ToArray();
        if (ImGui.SmallButton("全选")) foreach (var p in shown.Where(p => BatchProblem(p) == null)) batchPicked.Add(p.Path);
        ImGui.SameLine();
        if (ImGui.SmallButton("只选没有素材的"))
            foreach (var p in shown) { if (BatchProblem(p) == null && !IsRecorded(p)) batchPicked.Add(p.Path); else batchPicked.Remove(p.Path); }
        ImGui.SameLine();
        if (ImGui.SmallButton("全不选")) foreach (var p in shown) batchPicked.Remove(p.Path);
        if (ImGui.BeginChild("##batchList", new Vector2(-1, ImGui.GetTextLineHeightWithSpacing() * 10), true, ImGuiWindowFlags.None))
        {
            if (shown.Length == 0) ImGui.TextDisabled("此分组尚无预设");
            else if (ImGui.BeginTable("##batchTable", 5, ImGuiTableFlags.RowBg | ImGuiTableFlags.SizingFixedFit))
            {
                ImGui.TableSetupColumn("录");
                ImGui.TableSetupColumn("试播");
                ImGui.TableSetupColumn("特效", ImGuiTableColumnFlags.WidthStretch);
                ImGui.TableSetupColumn("画面大小");
                ImGui.TableSetupColumn("说明");
                ImGui.TableHeadersRow();
                foreach (var preset in shown) DrawBatchRow(library, preset, IsRecorded(preset));
                ImGui.EndTable();
            }
        }
        ImGui.EndChild();
        if (pickedPreset is { } selected && selected.Group == batchGroup)
        {
            PanelLook.Section("试播 · " + VisiblePresetLabel(selected.Name));
            DrawPlayback(selected, IsBusy());
            DrawPreviewCamera(selected);
            ImGui.Separator();
        }
        var picked = library.Presets.Where(p => batchPicked.Contains(p.Path) && BatchProblem(p) == null).ToArray();
        var elsewhere = picked.Where(p => p.Group != batchGroup).GroupBy(p => p.Group).ToArray();
        if (elsewhere.Length > 0)
        {
            WrappedPresetText("其他分组也有勾选，会一起录：" + string.Join("、", elsewhere.Select(g => $"{VisiblePresetLabel(g.Key)} {g.Count()} 个")) + "。");
            if (ImGui.SmallButton("只录这个分组"))
                foreach (var p in library.Presets.Where(p => p.Group != batchGroup)) batchPicked.Remove(p.Path);
        }
        ImGui.SetNextItemWidth(160);
        DrawSeconds("每个最长秒数###batchSeconds");
        int viewed = picked.Count(p => previewCameras?.Of(p.Path) != null);
        ImGui.Checkbox($"用各自记下的机位（勾选的 {picked.Length} 个里 {viewed} 个有）###batchViews", ref batchUsesViews);
        if (ImGui.IsItemHovered()) ImGui.SetTooltip("取消后，全部用开始时的镜头。");
        DrawExportSummary();
        DrawLabWarning();
        if (editorSeen && playError != null) WrappedPresetText(playError);
        ImGui.BeginDisabled(picked.Length == 0 || !CanPlay || !CanBegin() || batchAction != null);
        if (PanelLook.Primary($"开始批量录制（{picked.Length} 个）###batchStart")) batchAction = () => StartBatch(picked, batchUsesViews);
        ImGui.EndDisabled();
        if (batchNotice.Length > 0) WrappedPresetText(batchNotice);
    }

    private void DrawBatchRow(PresetLibrary library, EffectPreset preset, bool recorded)
    {
        string? problem = BatchProblem(preset);
        ImGui.PushID(preset.Path);
        ImGui.TableNextRow();
        ImGui.TableNextColumn();
        bool on = problem == null && batchPicked.Contains(preset.Path);
        ImGui.BeginDisabled(problem != null);
        if (ImGui.Checkbox("###pick", ref on))
        {
            if (on) batchPicked.Add(preset.Path); else batchPicked.Remove(preset.Path);
        }
        ImGui.EndDisabled();
        ImGui.TableNextColumn();
        bool playing = previewPath == preset.Path && Looping;
        ImGui.BeginDisabled(!CanPlay || PlaybackBlocked || IsBusy() || preset.IsSet && (preset.Parts == null || !canArrange));
        if (ImGui.SmallButton(playing ? "停止###play" : "播放###play"))
        {
            PickPreset(library, preset.Group, preset);
            playRequest = playing ? new(PlayAction.Stop, preset.Path, PresetSpawn.Ground)
                : new(PlayAction.Loop, preset.Path, SpawnFor(preset), ScaleFor(preset), preset.Parts);
        }
        ImGui.EndDisabled();
        ImGui.TableNextColumn();
        ImGui.BeginDisabled(IsBusy());
        if (ImGui.Selectable(VisiblePresetLabel(preset.Name) + "###name", pickedPreset?.Path == preset.Path)) PickPreset(library, preset.Group, preset);
        ImGui.EndDisabled();
        ImGui.TableNextColumn();
        if (previewCameras?.Of(preset.Path) is { } view) ImGui.TextUnformatted(view.Coverage);
        else ImGui.TextDisabled("—");
        ImGui.TableNextColumn();
        ImGui.TextDisabled(problem ?? (recorded ? "已有素材" : ""));
        ImGui.PopID();
    }

    private void DrawBatchRun(BatchQueue queue)
    {
        int done = queue.Items.Count(i => i.Status == BatchStatus.Done), failed = queue.Items.Count(i => i.Status == BatchStatus.Failed);
        ImGui.ProgressBar((done + failed) / (float)queue.Items.Count, new Vector2(-1, 0), $"{done + failed} / {queue.Items.Count}");
        if (queue.Finished)
        {
            int left = queue.Items.Count - done - failed;
            WrappedPresetText($"批量录制结束：录好 {done} 个，失败 {failed} 个" + (left > 0 ? $"，还没录 {left} 个。" : "。") + "请看一遍预览图，确认没有混进别的东西。");
            var again = queue.Items.Where(i => i.Status != BatchStatus.Done).Select(i => i.Path).ToHashSet();
            ImGui.BeginDisabled(again.Count == 0 || !CanPlay || !CanBegin() || batchAction != null);
            if (ImGui.Button($"重录没录成的（{again.Count} 个）###batchAgain"))
                batchAction = () => StartBatch(presetLibrary!.Presets.Where(p => again.Contains(p.Path)).ToArray(), batchUsesViews);
            ImGui.EndDisabled();
            ImGui.SameLine();
            if (ImGui.Button("返回选择"))
            {
                foreach (var item in queue.Items.Where(i => i.Status == BatchStatus.Done)) batchPicked.Remove(item.Path);
                batch = null;
            }
        }
        else DrawBatchStep(queue, "停止批量录制");
        if (batchNotice.Length > 0) WrappedPresetText(batchNotice);
        if (ImGui.BeginChild("##batchResults", new Vector2(-1, 0), true, ImGuiWindowFlags.None))
        {
            foreach (var item in queue.Items)
            {
                ImGui.PushID(item.Path);
                var (mark, color) = item.Status switch
                {
                    BatchStatus.Done => ("录好", new Vector4(0.5f, 0.9f, 0.5f, 1)), BatchStatus.Failed => ("失败", new Vector4(1f, 0.5f, 0.4f, 1)),
                    BatchStatus.Running => ("进行中", new Vector4(0.55f, 0.8f, 1f, 1)), _ => ("等待", new Vector4(0.6f, 0.6f, 0.6f, 1)),
                };
                ImGui.TextColored(color, mark);
                ImGui.SameLine();
                ImGui.TextUnformatted(item.Name);
                if (item.Folder is { } folder)
                {
                    ImGui.SameLine();
                    if (ImGui.SmallButton("在素材库中查看"))
                    {
                        ShowInLibrary(folder);
                        if (!IsBusy()) ScanExports();
                    }
                }
                if (item.Note.Length > 0) { ImGui.Indent(); WrappedPresetText(item.Note); ImGui.Unindent(); }
                ImGui.PopID();
            }
        }
        ImGui.EndChild();
    }

    // Where it is, and what can be done about it.
    private void DrawBatchStep(BatchQueue queue, string stop)
    {
        bool one = ReferenceEquals(queue, oneTake);
        Action halt = one ? queue.Abandon : queue.Stop;
        if (queue.Paused is { } paused)
        {
            ImGui.PushStyleColor(ImGuiCol.Text, Attention);
            WrappedPresetText(paused);
            ImGui.PopStyleColor();
            if (PanelLook.Primary("继续")) batchAction = queue.Resume;
            if (ImGui.IsItemHovered()) ImGui.SetTooltip(batchAims ? "镜头会自动摆好，角色要在暂停前的位置。" : "镜头和角色要和开始时一样。");
            ImGui.SameLine();
            if (ImGui.Button(batchAims ? "用现在的站位继续" : "用现在的机位继续")) batchAction = () => { batchScene = ReadBatchScene(); batchHeight?.Continue(batchScene.Position.Y); queue.Resume(); };
            if (ImGui.IsItemHovered()) ImGui.SetTooltip(batchAims ? "角色挪了地方时用这个，机位会跟着角色走。" : "后面的特效都用现在的机位录，和前面录好的大小、位置会不一致。");
            ImGui.SameLine();
            if (ImGui.Button(stop)) batchAction = halt;
        }
        else
        {
            string detail = queue.Step switch
            {
                BatchStep.Verify when verificationRun is { Phase: VerifyPhase.Empty or VerifyPhase.Playing } run => $" {run.Samples} 张",
                BatchStep.Record when genericTrial is { Recording: true, Writing: false } trial => FormattableString.Invariant($" {trial.Clock.Elapsed.TotalSeconds:0.0} 秒"),
                _ => "",
            };
            string? writing = queue.Step == BatchStep.Record && genericTrial is { Writing: true } written ? written.WritingNote : null;
            WrappedPresetText(queue.Current is { } current ? $"{current.Name}：{writing ?? BatchStepLabel(queue.Step) + detail}" : "正在准备下一个……");
            if (writing != null) WrappedPresetText(WritingHint);
            WrappedPresetText(queue.NeedsScene ? "请不要动镜头和角色。" : "剩下的只是保存和导出，可以移动镜头。");
            ImGui.BeginDisabled(queue.Stopping);
            if (ImGui.Button(queue.Stopping ? "正在停止……###batchStop" : stop + "###batchStop")) batchAction = halt;
            ImGui.EndDisabled();
            if (ImGui.IsItemHovered()) ImGui.SetTooltip(one ? "这次录的不要了。已经在导出的话会导出完，可以在素材库里删。" : "正在录的会放弃；已经录完的会保存并导出完。之前录好的都保留。");
        }
    }

    // Names of the takes in one group of the library, without their time. By name only: a renamed preset counts as new.
    private HashSet<string> RecordedNames(string group)
    {
        if (batchRecorded.TryGetValue(group, out var known) && Environment.TickCount64 - known.At < 10_000) return known.Names;
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (captureFolder is not { } captures) return names;   // asked again as soon as it is known
        try
        {
            string own = RecordingLabel.Clean(group, RecordingLabel.MaxGroup, PresetLibrary.DefaultGroup);
            foreach (string root in new[] { RecordingLabel.LibraryFolder(captures, null), RecordingLabel.LibraryFolder(captures, shortcutSettings.LibraryFolder) }.Distinct())
                foreach (string take in Directory.Exists(Path.Combine(root, own)) ? Directory.EnumerateDirectories(Path.Combine(root, own)) : [])
                    if (RecordedTake().Match(Path.GetFileName(take)) is { Success: true } match) names.Add(match.Groups[1].Value);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException or InvalidDataException) { }
        batchRecorded[group] = (Environment.TickCount64, names);
        return names;
    }

    [GeneratedRegex(@"^(.+)_\d{8}-\d{4}(?:-\d+)?\z")]
    private static partial Regex RecordedTake();
}
