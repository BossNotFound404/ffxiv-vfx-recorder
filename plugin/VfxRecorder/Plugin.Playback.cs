using Dalamud.Bindings.ImGui;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Plugin.Services;

namespace VfxRecorder;

// S10: play the selected preset from the panel, once or repeated, and learn from VFXEditor how an
// effect is played when the user plays it there. U3: the recorder plays it itself.
public sealed partial class Plugin
{
    private enum PlayAction { None, Once, Loop, Stop }

    private sealed record PlayRequest(PlayAction Action, string Path, PresetSpawn Spawn, EffectScale? Scale = null, IReadOnlyList<PresetPart>? Parts = null)
    {
        internal EffectScale Size => Scale ?? EffectScale.One;
    }

    private volatile PlayRequest? playRequest;
    private string? loopPath;
    private PresetSpawn loopSpawn;
    private EffectScale loopSize = EffectScale.One;
    private IReadOnlyList<PresetPart>? loopParts;
    // What the last set put on the screen.
    private readonly HashSet<object> setSpawns = [];
    private string setPath = "";
    private bool canResize, canArrange;
    private long loopRespawnAt;
    private readonly HashSet<object> ownSpawns = [];
    private readonly HashSet<object> lastSpawns = [];   // of the last round only
    private readonly HashSet<string> chosenSpawns = [];   // placed by hand since the start: not relearned
    private string playNotice = "";
    private string? playError;
    private long playCheckedTicks;
    private bool editorSeen;
    // Verification waits for the effect to be on screen before it samples.
    private long verifyPlaybackAt;
    private const long LoopDelayMs = 300, VerifySettleMs = 1000, VerifyShowMs = 2000;

    private bool Looping => loopPath != null;

    // Playing would spoil an empty-scene sample. Once those are taken, the effect is what is waited
    // for, and a take can use it at any time (S11b).
    private bool PlaybackBlocked => verifyAfterStop != null || IsBusy() && genericTrial == null &&
        verificationRun is not { StopReason.Length: 0, Phase: not (VerifyPhase.Empty or VerifyPhase.CheckScene or VerifyPhase.Analyze) };

    private void DrawPlayback(EffectPreset preset, bool busy)
    {
        var spawn = SpawnFor(preset);
        if (preset.IsSet) DrawSet(preset);
        else DrawPlace(preset, spawn, busy);
        EffectScale size = ScaleFor(preset);
        if (floorNotice is { } floor && floor.Path == preset.Path)
        {
            ImGui.PushStyleColor(ImGuiCol.Text, new System.Numerics.Vector4(1f, 0.6f, 0.2f, 1f));
            WrappedPresetText(floor.Text);
            ImGui.PopStyleColor();
        }
        bool usable = playError == null && editorSeen;
        ImGui.BeginDisabled(!usable || PlaybackBlocked || preset.IsSet && (preset.Parts == null || !canArrange));
        if (ImGui.Button("播放一次")) playRequest = new(PlayAction.Once, preset.Path, spawn, size, preset.Parts);
        ImGui.SameLine();
        if (ImGui.Button("循环播放")) playRequest = new(PlayAction.Loop, preset.Path, spawn, size, preset.Parts);
        ImGui.EndDisabled();
        ImGui.SameLine();
        ImGui.BeginDisabled(!usable);
        if (ImGui.Button("停止")) playRequest = new(PlayAction.Stop, preset.Path, spawn);
        ImGui.EndDisabled();
        if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
            ImGui.SetTooltip(UseOwn ? "停止循环，并清掉录制器放的所有特效。在 VFXEditor 里自己放的不受影响。"
                : "停止循环，并清掉 VFXEditor 里所有正在显示的预览，包括在编辑器里自己放的。");
        ImGui.SameLine();
        if (ImGui.SmallButton("复制路径")) ImGui.SetClipboardText(preset.Parts is { } own ? string.Join("\n", own.Select(p => p.Path).Distinct()) : preset.Path);
        ImGui.SameLine();
        if (ImGui.SmallButton("打开 VFXEditor"))
            playNotice = commands.ProcessCommand("/vfxedit") ? "" : "未找到 /vfxedit。请用 /xlplugins 安装或启用 VFXEditor。";
        if (playError != null) WrappedPresetText(playError);
        else if (verificationRun is { Phase: VerifyPhase.Empty }) ImGui.TextDisabled("正在采空场，采完就能播放。");
        else if (Looping) ImGui.TextDisabled(UseOwn ? "正在循环播放" : $"正在循环播放 · 由 VFXEditor {editorVersion} 播放，它的窗口不用打开");
        DrawEditorPreviews();
        if (playNotice.Length > 0) WrappedPresetText(playNotice);
    }

    private void DrawSet(EffectPreset preset)
    {
        if (preset.Parts is not { } parts)
        {
            WrappedPresetText("这个整套预设的部件信息丢失了，不能播放。请移除它，再从回放清单重新导入。");
            return;
        }
        WrappedPresetText($"整套播放：{parts.Count} 个部件同时放在脚下，位置、朝向和大小按游戏的场景文件。");
        if (ImGui.IsItemHovered()) ImGui.SetTooltip(string.Join("\n", parts.Select(p => p.Path)));
        if (editorSeen && playError == null && !canArrange) WrappedPresetText("这个版本的 VFXEditor 不能摆放部件，请改为逐个播放。");
    }

    private void DrawPlace(EffectPreset preset, PresetSpawn spawn, bool busy)
    {
        ImGui.BeginDisabled(busy);
        ImGui.TextUnformatted("播放位置");
        var advice = AdviceFor(preset.Path);
        foreach (var option in new[] { PresetSpawn.Ground, PresetSpawn.Self, PresetSpawn.Target, PresetSpawn.Link })
        {
            ImGui.SameLine();
            ImGui.BeginDisabled(advice.GroundOnly(preset.Path) && option != PresetSpawn.Ground);
            if (ImGui.RadioButton(EffectPreset.SpawnLabel(option) + (option == advice.Spawn ? "（推荐）" : "") + "###spawn" + option,
                    spawn == option) && option != preset.KnownSpawn)
            {
                chosenSpawns.Add(preset.Path);
                SetPresetSpawn(preset, option, $"已记为「{EffectPreset.SpawnLabel(option)}」。");
            }
            ImGui.EndDisabled();
        }
        ImGui.EndDisabled();
        ImGui.SameLine();
        ImGui.TextDisabled(preset.KnownSpawn == null ? "未记录" : "已记在预设里");
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip(advice.Reason + "\n\n脚下：放在角色站的位置。自身：挂在自己角色身上。目标：挂在当前选中的目标身上。自己 → 目标：连线专用，从自己连到选中的目标。\n" +
                "没有记录时按推荐播放，播放成功后自动记进预设；在 VFXEditor 里播放过的，照那里的方式记下。随时可以改选。");
        if (spawn == PresetSpawn.Link) WrappedPresetText("连线从自己连到终点，从验证到录制不要换终点。连线通常不会自己消失，看完点「停止」。");
        if (spawn == PresetSpawn.Link) DrawStandin(busy);
        if (advice.GroundOnly(preset.Path)) WrappedPresetText("场地特效没有角色挂点，只能放在脚下，会跟着角色的高度。" + (advice.PaintsFloor
            ? "它有贴在地面上的部分，角色要站在地板上。" : "下半部分被地面挡住时，把角色抬高再播放。"));
        if (spawn == PresetSpawn.Ground) DrawSize(preset, busy);
        else if (spawn != PresetSpawn.Link)
            WrappedPresetText(MarkerOf(preset.Path) == null ? "挂在角色身上的特效按原始大小播放。"
                : "挂在角色身上时不能调整大小，这个范围提示会按很小的原始大小播放。要按实战大小播放，请选「脚下」。");
    }

    private string editorVersion = "";

    private void SetPresetSpawn(EffectPreset preset, PresetSpawn spawn, string notice)
    {
        if (presetLibrary is not { } library) return;
        try
        {
            library.SetSpawn(preset.Path, spawn);
            SyncPresetSelection(library, presetGroup);
            playNotice = notice;
        }
        catch (Exception error) { playNotice = "无法保存播放位置。" + error.Message; }
    }

    private GameEffects? gameEffects;
    private OwnPlayback? own;
    private string? ownProblem;   // why the recorder cannot play by itself
    private bool UseOwn => own != null && !shortcutSettings.PlayWithEditor;
    private volatile bool changePlayer, clearEditor;
    private volatile int editorPreviews;   // played in VFXEditor, while the recorder plays its own
    private long editorCheckedTicks;

    // A game version where the functions are not found leaves playback to VFXEditor, as before.
    private void PrepareOwnPlayback(ISigScanner scanner, IGameInteropProvider interop)
    {
        try
        {
            gameEffects = new(scanner, interop, log);
            own = new(gameEffects, CharacterFor, presetData.FileExists);
        }
        catch (Exception error)
        {
            ownProblem = error is InvalidOperationException ? error.Message : "录制器不能自己播放特效。" + error.GetBaseException().Message;
            log.Warning(error, "The recorder cannot play effects by itself");
        }
    }

    private OwnPlayback.Character? CharacterFor(PresetSpawn spawn) =>
        (spawn == PresetSpawn.Target ? targets.Target : verificationObjects.LocalPlayer) is { } actor
            ? new(actor.GameObjectId, actor.Address, actor.Position, actor.Rotation) : null;

    private bool Here(ulong id, nint address) => verificationObjects.SearchById(id)?.Address == address;

    private void DrawPlayer()
    {
        bool editor = shortcutSettings.PlayWithEditor;
        ImGui.BeginDisabled(own == null || IsBusy());
        if (ImGui.Checkbox("改用 VFXEditor 播放特效", ref editor)) changePlayer = true;
        ImGui.EndDisabled();
        if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
            ImGui.SetTooltip("平时不用勾选：录制器自己播放，不需要 VFXEditor。\n如果某个特效播放得不对，可以勾选后用 VFXEditor 再放一次对比。");
        if (ownProblem != null) WrappedPresetText(ownProblem + "现在由 VFXEditor 播放。");
    }

    // They would be recorded too, and "stop" does not reach them.
    private void DrawEditorPreviews()
    {
        if (editorPreviews is not (> 0 and var count)) return;
        ImGui.PushStyleColor(ImGuiCol.Text, new System.Numerics.Vector4(1f, 0.6f, 0.2f, 1f));
        WrappedPresetText($"VFXEditor 里还有 {count} 个特效在播放，会一起录进去。");
        ImGui.PopStyleColor();
        if (ImGui.SmallButton("清掉 VFXEditor 里的特效")) clearEditor = true;
    }

    private VfxEditorPlayback FindEditor() => VfxEditorPlayback.Find(a => pi.GetPlugin(a) is { InternalName: "VFXEditor", IsLoaded: true });

    // What plays in VFXEditor while the recorder plays its own.
    private void WatchEditor()
    {
        bool clear = clearEditor;
        clearEditor = false;
        if (!clear && Environment.TickCount64 - editorCheckedTicks < 500) return;
        editorCheckedTicks = Environment.TickCount64;
        try
        {
            var editor = FindEditor();
            if (clear) editor.Clear();
            var shown = editor.Spawned();
            editorPreviews = shown.Count;
            LearnSpawn(shown);
        }
        catch (InvalidOperationException) { editorPreviews = 0; }   // not there, or not readable: nothing to say
    }

    private IEffectPlayer? Player()
    {
        if (UseOwn)
        {
            (playError, editorSeen, editorVersion, canResize, canArrange) = (null, true, "", true, true);
            return own;
        }
        try
        {
            editorPreviews = 0;
            var editor = FindEditor();
            (playError, editorSeen, editorVersion, canResize, canArrange) = (null, true, editor.Version, editor.CanResize, editor.CanArrange);
            return editor;
        }
        catch (InvalidOperationException error)
        {
            (playError, editorSeen) = (ownProblem + error.Message, true);
            loopPath = null;
            linkEnds = null;   // VFXEditor removes its previews when it unloads
            return null;
        }
    }

    // Framework thread.
    private void UpdatePlayback()
    {
        var request = Interlocked.Exchange(ref playRequest, null);
        bool due = request != null || resizeRequest != null || Looping || verifyPlaybackAt != 0 || autoPlay != null || linkEnds != null || verifyAfterStop != null ||
            changePlayer || clearEditor || own is { IsActive: true } || Environment.TickCount64 - playCheckedTicks > 500;
        if (!due) return;
        playCheckedTicks = Environment.TickCount64;
        inStudio = client.IsLoggedIn && StandsInStudio();
        CheckFloor();
        if (changePlayer)
        {
            changePlayer = false;
            if (!IsBusy())
            {
                RemoveOwnEffects();   // with the one that played them
                lastSpawns.Clear();
                shortcutSettings.PlayWithEditor = !shortcutSettings.PlayWithEditor;
                pi.SavePluginConfig(shortcutSettings);
            }
        }
        var editor = Player();
        if (verifyAfterStop is { } waiting && Environment.TickCount64 >= waiting.At)
        {
            verifyAfterStop = null;
            Interlocked.CompareExchange(ref verificationStartPath, waiting.Path, null);
        }
        if (editor == null) return;
        try
        {
            GuardLink(editor);
            // Every frame while something is on screen: it does not outlive the characters or the area.
            if (!InWorld) own?.Clear();
            else own?.DropLost(holder => Here(holder.Id, holder.Address));
            if (recordedLink && genericTrial is not { Recording: true, Exporting: false })
            {
                // The take is over; a tether would stay for good.
                recordedLink = false;
                linkEnds = null;
                editor.ClearLinks();
            }
            if (request is { Action: PlayAction.Stop })
            {
                loopPath = null;
                verifyPlaybackAt = 0;
                editor.Clear();
                ownSpawns.Clear();
                lastSpawns.Clear();
                playNotice = "";
                NotePreview(null);
            }
            else if (request != null && !InWorld) playNotice = "请等登录和切场完成，再播放。";
            else if (request != null)
            {
                verificationLooping |= verificationRun != null;   // ends with the verification it was played for
                loopPath = request.Action == PlayAction.Loop ? request.Path : null;
                (loopSpawn, loopSize, loopParts) = (request.Spawn, request.Size, request.Parts);
                PlayOnce(editor, request.Path, request.Spawn, request.Size, request.Parts);
                NotePreview(request.Path);
            }
            if (autoPlay is { } automatic)
            {
                autoPlay = null;
                // Asked for by a take that has been stopped or cancelled since: not played into the next thing.
                if (!Looping && linkEnds == null && InWorld && genericTrial is { Recording: true, Exporting: false, SaveRequested: false } trial &&
                    ReferenceEquals(trial, automatic.Take) && !trial.Stop.IsCancellationRequested)
                {
                    var play = automatic.Play;
                    PlayOnce(editor, play.Path, play.Spawn, play.Size, play.Parts);
                    recordedLink = play.Spawn == PresetSpawn.Link;
                    autoPlayed = true;
                    NotePreview(play.Path);
                }
            }
            var shown = editor.Spawned();
            ownSpawns.RemoveWhere(key => !shown.Any(s => Equals(s.Key, key)));
            setSpawns.RemoveWhere(key => !ownSpawns.Contains(key));
            lastSpawns.RemoveWhere(key => !ownSpawns.Contains(key));
            // A set is on screen until its last part is gone.
            bool Showing(string path) => loopParts != null && path == setPath ? setSpawns.Count > 0 : shown.Any(s => s.Path == path);
            if (resizeRequest is { } resize)
            {
                resizeRequest = null;
                if (loopPath == resize.Path) loopSize = resize.Size;
                foreach (var s in shown.Where(s => s.Path == resize.Path && ownSpawns.Contains(s.Key) && s.Spawn == PresetSpawn.Ground)) editor.Resize(s.Key, resize.Size);
            }
            if (loopPath is { } path && !Showing(path) && InWorld)
            {
                // Played to its end: repeat after a short pause, as VFXEditor's own loop does.
                if (loopRespawnAt == 0) loopRespawnAt = Environment.TickCount64 + LoopDelayMs;
                else if (Environment.TickCount64 >= loopRespawnAt) PlayOnce(editor, path, loopSpawn, loopSize, loopParts);
            }
            if (verifyPlaybackAt != 0 && Environment.TickCount64 >= verifyPlaybackAt && verificationRun is { Phase: VerifyPhase.AwaitPlayback } run)
            {
                // A short effect may be between two rounds just now.
                if (loopPath is { } looped && Showing(looped))
                {
                    verifyPlaybackAt = 0;
                    run.StartPlaying.TrySetResult();
                }
                else if (loopPath == null || Environment.TickCount64 >= verifyPlaybackAt + VerifyShowMs)
                {
                    verifyPlaybackAt = 0;
                    playNotice = "特效没有播放出来，没有开始采样。请检查播放位置，或自己播放后点「已在播放，采样」。";
                }
            }
            if (UseOwn) WatchEditor();
            else LearnSpawn(shown);
        }
        catch (Exception error)
        {
            loopPath = null;
            verifyPlaybackAt = 0;
            playNotice = "播放没有完成：" + error.GetBaseException().Message;
            log.Warning(error, "Playback failed");
        }
    }

    // All parts in one frame, so that they start together.
    private void PlaySet(IEffectPlayer editor, string path, IReadOnlyList<PresetPart> parts)
    {
        if (!editor.CanArrange) throw new InvalidOperationException("这个版本的 VFXEditor 不能摆放部件，请改为逐个播放。");
        // Checked first: a set with a part missing would look finished.
        if (parts.FirstOrDefault(p => !presetData.FileExists(p.Path)) is { } missing) throw new InvalidOperationException("游戏里没有这个部件：" + missing.Path);
        var player = verificationObjects.LocalPlayer ?? throw new InvalidOperationException("读取不到当前角色，请等登录完成。");
        setSpawns.Clear();
        lastSpawns.Clear();
        setPath = path;
        foreach (var part in parts)
        {
            var before = editor.Spawned().Select(s => s.Key).ToHashSet();
            editor.Play(part.Path, PresetSpawn.Ground);
            var added = editor.Spawned().Where(s => !before.Contains(s.Key)).ToList();
            if (added.Count == 0) throw new InvalidOperationException($"没有放出部件 {part.Path}，整套不完整。请点「停止」清掉其余部件。");
            var (position, turn) = part.Place(PlaceOf(player.Position), player.Rotation);
            foreach (var s in added)
            {
                ownSpawns.Add(s.Key);
                setSpawns.Add(s.Key);
                lastSpawns.Add(s.Key);
                editor.Arrange(s.Key, position, turn, part.Scale);
                OpenFade(editor, s.Key, part.Path);
            }
        }
        playNotice = "";
    }

    private void PlayOnce(IEffectPlayer editor, string path, PresetSpawn spawn, EffectScale size, IReadOnlyList<PresetPart>? parts)
    {
        loopRespawnAt = 0;
        if (parts != null) { PlaySet(editor, path, parts); return; }
        if (path.StartsWith(PresetLibrary.SetFolder, StringComparison.Ordinal)) throw new InvalidOperationException("这个整套预设的部件信息丢失了，请重新导入。");
        var before = editor.Spawned().Select(s => s.Key).ToHashSet();
        if (spawn == PresetSpawn.Link)
        {
            // The game gets this path directly: a missing file must not reach it.
            if (!presetData.FileExists(path)) throw new InvalidOperationException("游戏里没有这个特效文件。");
            var from = verificationObjects.LocalPlayer;
            if (standin.Exists)
            {
                if (!standin.Shown || !standin.Alive) throw new InvalidOperationException("替身还在载入，请稍等再播放。");
                editor.PlayLink(path, from?.Address ?? 0, standin.Address);
                linkEnds = ((from!.GameObjectId, from.Address), (0, standin.Address, true));
            }
            else
            {
                var to = targets.Target;
                editor.PlayLink(path, from?.Address ?? 0, to?.Address ?? 0);
                linkEnds = ((from!.GameObjectId, from.Address), (to!.GameObjectId, to.Address, false));
            }
        }
        else editor.Play(path, spawn);
        lastSpawns.Clear();
        // The bars of a cross come in the same frame, so that they start together.
        foreach (float turn in spawn == PresetSpawn.Ground && editor.CanArrange && MarkerOf(path) is { } shape ? shape.Turns : [0])
        {
            if (turn != 0) editor.Play(path, spawn);
            var added = editor.Spawned().Where(s => !before.Contains(s.Key)).ToList();
            if (added.Count == 0)
                throw new InvalidOperationException(spawn == PresetSpawn.Target
                    ? "没有播放出来。「目标」需要先选中一个目标。"
                    : turn != 0 ? "十字只放出了一条。请点「停止」，再播放一次。" : "没有播放出来。请确认角色已经载入，路径在游戏里存在。");
            foreach (var s in added)
            {
                before.Add(s.Key);
                ownSpawns.Add(s.Key);
                lastSpawns.Add(s.Key);
                if (spawn == PresetSpawn.Ground && (turn != 0 || BatchActive && batchLift != 0) && verificationObjects.LocalPlayer is { } player)
                    editor.Arrange(s.Key, PlaceOf(player.Position), player.Rotation + turn, size);
                else if (spawn == PresetSpawn.Ground && size != EffectScale.One) editor.Resize(s.Key, size);
                OpenFade(editor, s.Key, path);
            }
        }
        playNotice = "";
        // It worked this way: the preset keeps it, also when it is shared.
        if (pickedPreset is { KnownSpawn: null } preset && preset.Path == path)
            SetPresetSpawn(preset, spawn, $"已把播放位置「{EffectPreset.SpawnLabel(spawn)}」记进预设。");
        if (editor.CanResize && spawn == PresetSpawn.Ground && pickedPreset is { } sized && sized.Path == path && MarkerOf(path) is { } marker &&
            (sized.Size == null || marker.HasWidth && sized.Width == null))
        {
            var played = DimensionsFor(sized);
            SetSize(sized, played.Size, played.Width, sized.Height);
        }
    }

    // In the same update that made the effect, before the game draws it.
    private void OpenFade(IEffectPlayer editor, object key, string path)
    {
        var result = EffectFade.Open(editor.EffectAddress(key), out string before);
        if (result == EffectFade.Result.Opened) log.Information("Distance fade of {Path} taken off: {Before}", path, before);
        else if (result == EffectFade.Result.Unknown) log.Warning("Distance fade of {Path} left alone, not as expected: {Before}", path, before);
    }

    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, SpawnAdvice> spawnAdvice = new();

    private PresetSpawn SpawnFor(EffectPreset preset) => preset.IsSet ? PresetSpawn.Ground : AdviceFor(preset.Path).Settle(preset.Path, preset.KnownSpawn);

    // From the game's own file, read once per effect.
    private SpawnAdvice AdviceFor(string path) => spawnAdvice.GetOrAdd(path, key =>
    {
        try { return presetData.GetFile(key) is { } file ? SpawnAdvice.FromEffect(file.Data) : SpawnAdvice.FromPath(key); }
        catch (Exception error)
        {
            log.Debug(error, "Could not read the binders of {Path}", key);
            return SpawnAdvice.FromPath(key);
        }
    });

    // The two characters of a tether on screen. The effect refers to both, so it goes before either
    // is gone: checked every frame, and not kept over a change of area.
    private ((ulong Id, nint Address) From, (ulong Id, nint Address, bool Standin) To)? linkEnds;

    // Nobody watches the two characters of a tether once this plugin is gone, and nobody ends a loop or a batch.
    // What was put into the game goes: its effects, the stand-in, the character's height and the camera of a batch.
    // What the user plays in VFXEditor stays.
    private void CleanUpOnUnload()
    {
        if (framework.IsFrameworkUnloading) return;
        int taken = 0;
        void Step(Action step)
        {
            try { step(); }
            catch (Exception error) { log.Warning(error, "Could not clean up everything while unloading"); }
        }
        void CleanUp()
        {
            if (Interlocked.Exchange(ref taken, 1) != 0) return;   // too late: given up below
            Step(RemoveOwnEffects);
            Step(standin.Remove);   // after the tether, which refers to it
            if (BatchActive) Step(PutBackAfterBatch);
            Step(ReleaseLimits);
        }
        try
        {
            if (framework.IsInFrameworkUpdateThread) CleanUp();
            else if (!framework.RunOnFrameworkThread(CleanUp).Wait(TimeSpan.FromSeconds(1)) && Interlocked.Exchange(ref taken, 1) == 0)
                log.Warning("The game did not give time to clean up while unloading");
        }
        catch (Exception error) { log.Warning(error, "Could not clean up while unloading"); }
    }

    private void RemoveOwnEffects()
    {
        (loopPath, linkEnds) = (null, null);
        own?.Clear();   // nothing in it is anybody else's
        if (UseOwn) { ownSpawns.Clear(); return; }
        if (ownSpawns.Count == 0 && !standin.Exists || Player() is not { } editor) return;
        editor.ClearLinks();
        var left = editor.Spawned();
        // In a form of the list that cannot remove one alone, only when nothing else is there.
        if (left.All(s => ownSpawns.Contains(s.Key))) editor.Clear();
        else foreach (var s in left.Where(s => ownSpawns.Contains(s.Key))) editor.Remove(s.Key);
        ownSpawns.Clear();
    }

    private bool InWorld => client.IsLoggedIn && !ChangingArea && verificationObjects.LocalPlayer != null;

    private void GuardLink(IEffectPlayer editor)
    {
        if (linkEnds is not { } ends) return;
        if (client.IsLoggedIn && !condition[ConditionFlag.BetweenAreas] && !condition[ConditionFlag.BetweenAreas51] &&
            Here(ends.From.Id, ends.From.Address) && (ends.To.Standin ? standin.Alive && standin.Address == ends.To.Address : Here(ends.To.Id, ends.To.Address)))
        {
            if (!editor.Spawned().Any(s => s.Spawn == null)) linkEnds = null;   // stopped or ended
            return;
        }
        linkEnds = null;
        loopPath = null;
        editor.ClearLinks();
        playNotice = "目标不在了，已清掉连线。";
    }

    // A preview the user started in VFXEditor tells how this effect is played.
    private void LearnSpawn(List<(object Key, string Path, PresetSpawn? Spawn)> shown)
    {
        // VFXEditor cannot play a tether between two characters: how it was tried there says nothing.
        // One placed by hand stays: the same effect still playing there would undo the choice at once.
        if (pickedPreset is not { } preset || AdviceFor(preset.Path).TwoEnds || chosenSpawns.Contains(preset.Path)) return;
        var theirs = shown.FirstOrDefault(s => s.Path == preset.Path && s.Spawn != null && !ownSpawns.Contains(s.Key));
        if (theirs.Spawn is { } spawn && spawn != preset.KnownSpawn)
            SetPresetSpawn(preset, spawn, $"已按 VFXEditor 里的播放方式，把这个预设记为「{EffectPreset.SpawnLabel(spawn)}」。");
    }

    // S10: starting a take plays the effect once, when recording has started.
    private sealed record AutoPlay(PlayRequest Play, GenericTrial Take);
    private volatile AutoPlay? autoPlay;
    private bool autoPlayed;   // read by a batch, which must not save an empty take

    // The loop a verification started ends with it.
    private void StopVerificationPlayback()
    {
        verifyPlaybackAt = 0;
        if (!verificationLooping) return;
        verificationLooping = false;
        playRequest = new(PlayAction.Stop, "", PresetSpawn.Ground);
    }

    private void StartVerificationPlayback(EffectPreset preset)
    {
        verificationLooping = true;
        verifyPlaybackAt = Environment.TickCount64 + VerifySettleMs;
        playRequest = new(PlayAction.Loop, preset.Path, SpawnFor(preset), ScaleFor(preset), preset.Parts);
    }

    private bool CanPlay => editorSeen && playError == null;

    private bool verificationLooping, recordedLink;

    // An effect still on screen ends before the empty scene is sampled.
    private (string Path, long At)? verifyAfterStop;

    private void StartVerification(string path)
    {
        if (!CanPlay || !Looping && ownSpawns.Count == 0)
        {
            Interlocked.CompareExchange(ref verificationStartPath, path, null);
            return;
        }
        playRequest = new(PlayAction.Stop, path, PresetSpawn.Ground);
        verifyAfterStop = (path, Environment.TickCount64 + 500);
    }

    // A take that plays its own tether needs the target from the start.
    private string? TetherProblem(EffectPreset preset) =>
        shortcutSettings.PlayOnRecord && CanPlay && !Looping && linkEnds == null && SpawnFor(preset) == PresetSpawn.Link && !standin.Exists &&
        (targets.Target is not { } target || target.Address == verificationObjects.LocalPlayer?.Address)
            ? "连线要先选中自己以外的一个目标，或放一个替身，再开始录制。" : null;
}
