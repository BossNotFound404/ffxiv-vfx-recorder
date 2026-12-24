using System.Diagnostics;
using Dalamud.Bindings.ImGui;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Game.Command;
using Dalamud.Plugin;
using Dalamud.Plugin.Ipc;
using Dalamud.Plugin.Services;
using RoundTableStudio;

namespace VfxRecorder;

public sealed partial class Plugin : IDalamudPlugin
{
    private readonly IDalamudPluginInterface pi;
    private readonly ICommandManager commands;
    private readonly IClientState client;
    private readonly ICondition condition;
    private readonly IFramework framework;
    private readonly IPluginLog log;
    private readonly IDataManager presetData;
    private readonly ITargetManager targets;
    private readonly ICallGateProvider<bool> busyProvider;
    private readonly ICallGateProvider<bool> sceneProvider;
    private readonly ICallGateSubscriber<bool> studioTransition;
    private readonly ICallGateSubscriber<(bool On, System.Numerics.Vector3 Place)> studioFreeCamera;
    private readonly ICallGateSubscriber<System.Numerics.Vector3, bool> studioMoveCamera;
    private readonly ICallGateSubscriber<float, bool> studioCharacterHeight;
    private readonly CancellationTokenSource lifetime = new();
    private bool open;
    private bool selectTower;
    private enum CaptureMode { Manual, Automatic, Fixed }
    private CaptureMode captureMode = CaptureMode.Manual;
    private bool towerByDuration = true;
    private float towerSeconds = 4;
    private int towerFrames = 240;
    private CaptureJob? job;
    private CaptureJob? result;
    private string status = "";
    private string? output;

    private sealed class CaptureJob(bool tower, string notice)
    {
        internal bool Tower => tower || TowerTake != null;
        internal volatile string Notice = notice;
        internal volatile string? RawIndex;
        internal volatile bool UsingScene;
        internal volatile bool CanCancel;
        internal volatile bool CancelRequested;
        internal volatile bool StopRequested;
        internal volatile bool ManualRecordingAcknowledged;
        internal bool ManualStop;
        internal bool AutoStart;
        internal bool FromSavedRecording;
        internal bool HasImporter;
        internal bool RetryUseful = true;
        internal string? Detail;
        internal FanSequenceRecording? Fan;
        internal TowerRecording? TowerTake;
        internal Task<string?> Work = null!;
        internal bool CanExport => Fan?.CanExport == true || TowerTake?.CanExport == true;
    }

    public Plugin(IDalamudPluginInterface pi, ICommandManager commands, IClientState client, ICondition condition,
        IFramework framework, IPluginLog log, IKeyState keys, ITextureProvider textures, IDataManager presetData,
        IGameGui gameGui, IObjectTable objects, ITargetManager targets)
    {
        this.pi = pi;
        this.commands = commands;
        this.client = client;
        this.condition = condition;
        this.framework = framework;
        this.log = log;
        this.presetData = presetData;
        verificationGameGui = gameGui;
        verificationObjects = objects;
        this.targets = targets;
        InitializePresets();
        this.keys = keys;
        this.reviewTextures = textures;
        shortcutSettings = pi.GetPluginConfig() as RecorderShortcutSettings ?? new RecorderShortcutSettings();
        FanSequenceBridge.ReferenceRequested = shortcutSettings.ReferenceCapture;
        FanSequenceBridge.StageRequested = shortcutSettings.ReferenceStageDiagnostic;
        FanSequenceBridge.ContinuousRequested = shortcutSettings.ReferenceContinuousDiagnostic;
        studioTransition = pi.GetIpcSubscriber<bool>("RoundTableStudio.IsTransitioning");
        studioFreeCamera = pi.GetIpcSubscriber<(bool, System.Numerics.Vector3)>("RoundTableStudio.FreeCamera");
        studioMoveCamera = pi.GetIpcSubscriber<System.Numerics.Vector3, bool>("RoundTableStudio.MoveFreeCamera");
        studioCharacterHeight = pi.GetIpcSubscriber<float, bool>("RoundTableStudio.SetCharacterHeight");
        busyProvider = pi.GetIpcProvider<bool>("VfxRecorder.IsBusy");
        busyProvider.RegisterFunc(IsBusy);
        sceneProvider = pi.GetIpcProvider<bool>("VfxRecorder.IsUsingScene");
        sceneProvider.RegisterFunc(IsUsingScene);
        commands.AddHandler("/vfxrec", new CommandInfo((_, args) => HandleCommand(args))
        {
            HelpMessage = "打开特效录制面板。start 用已验证的绘制开始录制，stop 停止并保存，toggle 切换录制。"
        });
        pi.UiBuilder.Draw += Draw;
        pi.UiBuilder.OpenMainUi += Show;
        RegisterStandin();
        framework.Update += Update;
    }

    private void Show() => open = true;

    private static readonly string DisplayVersion =
        typeof(Plugin).Assembly.GetName().Version is { } v ? $"{v.Major}.{v.Minor}.{v.Build}" : "";

    // A batch is busy between its steps too; the steps themselves ask for WorkBusy (R3).
    private bool IsBusy() => WorkBusy() || BatchActive;

    private bool WorkBusy() => job != null || RendererFrameBusy || ReviewBusy || VerificationBusy || drawReviewTask != null || StillBusy ||
        FolderWorkBusy;

    private bool IsUsingScene() => job?.UsingScene == true || RendererFrameBusy || VerificationUsingScene || batch is { NeedsScene: true };

    // Absent (not installed, or too old for this question) means free. A studio that is there but
    // cannot answer counts as busy: it may be moving the character right now (S9).
    private string? StudioFault { get; set; }
    private bool StudioTransitioning()
    {
        if (!studioTransition.HasFunction) { StudioFault = null; return false; }
        try
        {
            bool moving = studioTransition.InvokeFunc();
            StudioFault = null;
            return moving;
        }
        catch (Exception e)
        {
            if (StudioFault == null) log.Warning(e, "The studio plugin did not answer");
            StudioFault = "绿幕插件没有正常响应，为避免录到切换中的画面，暂不开始录制。请稍后再试，或在插件列表里重新加载绿幕。";
            return true;
        }
    }

    private bool CanBegin() => !IsBusy() && SceneReady();

    private bool SceneReady() => client.IsLoggedIn &&
        !condition[ConditionFlag.BetweenAreas] && !condition[ConditionFlag.BetweenAreas51] && !StudioTransitioning();

    private void Draw()
    {
        NoteTyping();
        NoteViewport();
        savedDialogs.Draw();
        if (!open) return;
        ImGui.SetNextWindowSize(new System.Numerics.Vector2(560, 520), ImGuiCond.FirstUseEver);
        bool visible = ImGui.Begin($"VFX Recorder {DisplayVersion} / 特效录制###VfxRecorderMain", ref open);
        // S10: recording, and the library of what was recorded.
        bool tabs = visible && ImGui.BeginTabBar("###vfxRecorderTabs");
        if (tabs && ImGui.BeginTabItem("录制###recordTab"))
        {
            ImGui.TextColored(new System.Numerics.Vector4(0.55f, 0.8f, 1f, 1f), "步骤 1 · 选择特效");
            if (BatchActive) WrappedPresetText("正在批量录制，进度和停止按钮在「批量录制」标签页。");
            else DrawPresetPicker();
            if ((verificationRun != null || genericTrial != null) && Environment.TickCount64 - shortcutNoticeTicks > 8000)
                shortcutNotice = "";
            if (shortcutNotice.Length > 0) WrappedPresetText(shortcutNotice);
            if (StudioFault is { } fault && fault != shortcutNotice) WrappedPresetText(fault);
            // Every preset takes the generic path (S6h); the blue fan and the tower used to skip it.
            if (!BatchActive && pickedPreset is { } candidate) DrawPresetVerification(candidate);
            // 0.6: the blue-fan / tower specific recorders predate generic recording. Hidden since S7
            // unless asked for below; opening an earlier recording still reports its progress here.
            bool active = job != null || result != null || status.Length != 0;
            if (!shortcutSettings.ShowLegacyRecorder) { if (active) DrawResult(); }
            else if (SelectedPresetCanRecord || active)
            {
                ImGui.Separator();
                if (job != null) ImGui.SetNextItemOpen(true);
                if (ImGui.TreeNode("专用录制（蓝扇 / 分摊塔，旧流程，备选）###legacyCapture"))
                {
                    if (SelectedPresetCanRecord && job == null) DrawCaptureControls();
                    DrawResult();
                    ImGui.TreePop();
                }
            }
            ImGui.BeginDisabled(VerificationBusy || drawReviewTask != null);
            DrawReview();
            ImGui.EndDisabled();
            ImGui.Separator();
            if (ImGui.TreeNode("更多操作"))
            {
                WrappedPresetText("以前的录制、补导出和压缩原始数据都在「素材库」标签页。");
                ImGui.Separator();
                if (!IsBusy()) DrawSavedRecording();
                DrawSavedDrawReview();
                if (job == null && result is { } last)
                {
                    if (last.RawIndex is { } raw)
                    {
                        ImGui.TextWrapped(raw);
                        if (ImGui.Button("打开原始录制目录")) OpenDirectory(Path.GetDirectoryName(raw)!);
                        ImGui.SameLine();
                        if (ImGui.Button("复制原始索引路径")) ImGui.SetClipboardText(raw);
                    }
                    if (last.Detail is { } detail)
                    {
                        ImGui.TextWrapped(detail);
                        if (ImGui.Button("复制错误详情")) ImGui.SetClipboardText(detail);
                    }
                }
                DrawRendererFrame();
                ImGui.Separator();
                if (ImGui.TreeNode("快捷键与命令###moreShortcut"))
                {
                    DrawShortcutSettings();
                    ImGui.TreePop();
                }
                ImGui.Separator();
                bool legacyRecorder = shortcutSettings.ShowLegacyRecorder;
                if (ImGui.Checkbox("显示旧的专用录制（蓝扇 / 分摊塔）", ref legacyRecorder))
                {
                    shortcutSettings.ShowLegacyRecorder = legacyRecorder;
                    pi.SavePluginConfig(shortcutSettings);
                }
                if (legacyRecorder)
                    WrappedPresetText("旧流程不用验证，分摊塔最长可录 15 秒，但只录预先登记的绘制，蓝扇会缺扇尖的光晕。");
                ImGui.TreePop();
            }
            ImGui.EndTabItem();
        }
        if (tabs)
        {
            if (ImGui.BeginTabItem("从录像添加###replayTab"))
            {
                DrawReplay();
                ImGui.EndTabItem();
            }
            if (ImGui.BeginTabItem("批量录制###batchTab", selectBatchTab ? ImGuiTabItemFlags.SetSelected : ImGuiTabItemFlags.None))
            {
                DrawBatch();
                ImGui.EndTabItem();
            }
            if (ImGui.BeginTabItem("素材库###libraryTab", selectLibraryTab ? ImGuiTabItemFlags.SetSelected : ImGuiTabItemFlags.None))
            {
                DrawLibrary();
                ImGui.EndTabItem();
            }
            selectLibraryTab = selectBatchTab = false;
            ImGui.EndTabBar();
        }
        ImGui.End();
    }

    private void DrawCaptureControls()
    {
        ImGui.Separator();
        // The fixed recorder selects known textures only; S6 found the glow at the fan's tip missing.
        WrappedPresetText(selectTower ? "不用验证就能录，但只录预先登记的绘制。一般请用上面的通用录制。"
            : "不用验证就能录，但只录预先登记的绘制：实测缺少扇尖的紫色光晕。一般请用上面的通用录制。");
        ImGui.BeginDisabled(IsBusy());
        ImGui.TextUnformatted("录制方式");
        if (ImGui.RadioButton("手动开始 / 停止", captureMode == CaptureMode.Manual)) captureMode = CaptureMode.Manual;
        ImGui.SameLine();
        if (ImGui.RadioButton("等特效出现", captureMode == CaptureMode.Automatic)) captureMode = CaptureMode.Automatic;
        ImGui.SameLine();
        if (ImGui.RadioButton("立即录一段", captureMode == CaptureMode.Fixed)) captureMode = CaptureMode.Fixed;
        int count = captureMode == CaptureMode.Manual ? ManualLimit(selectTower) :
            selectTower ? DrawTowerDuration() : FanSequenceBridge.FrameCount;
        string duration = FormattableString.Invariant($"按 60 帧/秒采 {count} 帧（约 {count / 60.0:0.##} 秒）");
        if (captureMode == CaptureMode.Manual)
        {
            ImGui.TextWrapped($"看到「正在录制」后播放特效，播完点「停止并保存」。上限 {count} 帧（约 {count / 60} 秒），录满后进入回看。");
        }
        else ImGui.TextWrapped(captureMode == CaptureMode.Automatic
            ? $"先保持空场，看到「等待特效」后触发。识别到特效后{duration}。最多等 2 分钟。"
            : $"发出请求后立即触发特效。采集扩展收到请求后{duration}。");
        if (captureMode == CaptureMode.Fixed && !selectTower)
            ImGui.TextWrapped("旧版中央取样模式录 240 个连续游戏画面，时长随游戏帧率变化。");
        // References are recorded in manual takes only.
        if (captureMode == CaptureMode.Manual && DrawReferenceOptions()) pi.SavePluginConfig(shortcutSettings);
        bool canBegin = CanBegin();
        DrawLabWarning();
        ImGui.BeginDisabled(!canBegin);
        if (ImGui.Button(captureMode == CaptureMode.Automatic ? "准备录制" : "开始录制")) BeginCapture(selectTower, count);
        ImGui.EndDisabled();
        if (selectTower && captureMode == CaptureMode.Manual) DrawEditorGroundAction();
        if (!client.IsLoggedIn) ImGui.TextWrapped("登录角色后即可录制。");
        else if (!canBegin) ImGui.TextWrapped("请等当前切场或采集完成。");
        ImGui.EndDisabled();
    }

    private int DrawTowerDuration()
    {
        if (ImGui.RadioButton("按时长", towerByDuration)) towerByDuration = true;
        ImGui.SameLine();
        if (ImGui.RadioButton("按帧数", !towerByDuration)) towerByDuration = false;
        if (towerByDuration)
        {
            if (ImGui.InputFloat("时长（秒）", ref towerSeconds, 0.5f, 1, "%.3f"))
                towerSeconds = float.IsFinite(towerSeconds)
                    ? Math.Clamp(towerSeconds, (float)TowerSequence.MinFrames / TowerSequence.Fps,
                        (float)TowerSequence.MaxFrames / TowerSequence.Fps) : 4;
            return Math.Clamp((int)MathF.Round(towerSeconds * TowerSequence.Fps, MidpointRounding.AwayFromZero),
                TowerSequence.MinFrames, TowerSequence.MaxFrames);
        }
        if (ImGui.InputInt("采样帧数", ref towerFrames))
            towerFrames = Math.Clamp(towerFrames, TowerSequence.MinFrames, TowerSequence.MaxFrames);
        return towerFrames;
    }

    private void DrawResult()
    {
        if (job is { } active)
        {
            ImGui.Separator();
            ImGui.TextWrapped(active.StopRequested && active.UsingScene ? "已请求停止，正在等采集扩展保存原始帧。" :
                active.CancelRequested && active.UsingScene ? "已请求取消，正在等采集扩展结束本次录制。" : active.Notice);
            if (active.ManualStop && active.UsingScene && !active.StopRequested && !active.CancelRequested && ImGui.Button("停止并保存"))
                active.StopRequested = true;
            if (active.CanCancel && active.UsingScene && !active.StopRequested && !active.CancelRequested && ImGui.Button("取消本次录制"))
                active.CancelRequested = true;
            return;
        }

        if (status.Length != 0)
        {
            ImGui.Separator();
            ImGui.TextWrapped(status);
        }
        if (output is { } directory && ImGui.Button("打开 AE 素材目录")) OpenDirectory(directory);
        if (output == null && result is { CanExport: true, RetryUseful: true, ManualStop: false } retry)
        {
            ImGui.BeginDisabled(IsBusy());
            if (ImGui.Button("重试整理")) BeginCapture(retry.Tower, retry: retry);
            ImGui.EndDisabled();
        }
    }

    private void OpenDirectory(string path)
    {
        try { Process.Start(new ProcessStartInfo(path) { UseShellExecute = true })?.Dispose(); }
        catch (Exception error)
        {
            log.Warning(error, "Cannot open recording directory");
            status = $"无法打开录制目录。{error.Message}";
        }
    }

    private void BeginCapture(bool tower, int count = 0, CaptureJob? retry = null)
    {
        if (IsBusy() || retry == null && (!SelectedPresetCanRecord || tower != selectTower || !CanBegin())) return;
        ClearReview();
        var capture = new CaptureJob(tower, retry == null ? "正在连接采集扩展。" : "正在本机重新整理 AE 素材。")
        {
            AutoStart = retry == null && captureMode == CaptureMode.Automatic,
            ManualStop = retry == null && captureMode == CaptureMode.Manual,
            RawIndex = retry?.RawIndex,
            Fan = retry?.Fan,
            TowerTake = retry?.TowerTake,
            UsingScene = retry == null,
        };
        var assembly = pi.AssemblyLocation;
        var cancellation = lifetime.Token;
        job = capture;
        capture.Work = Task.Run(() => CaptureAsync(capture, assembly, count, cancellation), cancellation);
    }

    private static async Task<string?> CaptureAsync(CaptureJob capture, FileInfo assembly, int count, CancellationToken cancellation)
    {
        try
        {
            if (capture.UsingScene)
                await RecordAsync(capture, assembly, count, cancellation).ConfigureAwait(false);
        }
        finally { capture.UsingScene = false; }

        if (capture.ManualStop) return null;

        if (capture.TowerTake is { CanExport: true } tower)
        {
            bool existing = Directory.Exists(TowerSequence.OutputPath(tower));
            string? exe = existing ? null : TowerSequence.ToolPath(assembly);
            if (!existing && exe == null) return null;
            capture.Notice = "正在本机整理分摊塔 AE 素材。可以移动角色或切换场地，请保持插件开启。";
            return await TowerSequence.ExportAsync(exe, tower, cancellation, available => capture.HasImporter = available).ConfigureAwait(false);
        }
        if (capture.Fan is not { CanExport: true } fan) return null;

        string exporter = FanSequenceExporter.ToolPath(assembly);
        if (!Directory.Exists(FanSequenceExporter.OutputPath(fan)) && !File.Exists(exporter)) return null;
        capture.Notice = "正在本机整理蓝扇 AE 素材。可以移动角色或切换场地，请保持插件开启。";
        return await FanSequenceExporter.ExportAsync(exporter, fan, cancellation).ConfigureAwait(false);
    }

    private static async Task RecordAsync(CaptureJob capture, FileInfo assembly, int count, CancellationToken cancellation)
    {
        var session = FanSequenceBridge.CurrentSession();
        string effect = capture.Tower ? "分摊塔" : "蓝扇";
        string perform = capture.Tower ? "单独播放 m0119 分摊塔地面预览" : "施放一次蓝扇";
        void Requested() => capture.Notice = capture.ManualStop
            ? "已发出手动录制请求，正在等采集扩展确认起录。"
            : capture.AutoStart
            ? "正在确认空场，等到「等待特效」再开始播放或施放。"
            : $"已发出即时录制请求，请立刻{perform}，保持机位直至采集结束。";
        void Progress(SequenceSignal signal)
        {
            if (capture.ManualStop && signal == SequenceSignal.Capturing)
                capture.ManualRecordingAcknowledged = true;
            capture.Notice = capture.ManualStop
                ? $"正在录制{effect}。现在可以{perform}，结束时点「停止并保存」。最多采 {count} 帧。"
                : signal == SequenceSignal.WaitingForEffect
                ? $"等待特效。现在可以{perform}，出现时自动开始。"
                : capture.Tower
                    ? "采集中。保持机位，持续播放分摊塔。录满所选帧数会自动停止，塔可以留在场上。"
                    : $"采集中。已识别{effect}，保持机位，让蓝扇播完并自然消失。录满后自动整理。";
            capture.CanCancel = true;
        }
        if (capture.Tower)
        {
            capture.TowerTake = await TowerSequence.RecordAsync(session, count, report =>
            {
                capture.RawIndex = report;
                Requested();
            }, cancellation, capture.AutoStart, Progress, () => capture.CancelRequested, capture.ManualStop, () => capture.StopRequested)
                .ConfigureAwait(false);
            return;
        }

        bool paced = capture.ManualStop;
        if (!capture.ManualStop)
        {
            string exporter = FanSequenceExporter.ToolPath(assembly);
            paced = capture.AutoStart ? FanSequenceExporter.SupportsAutoStart(exporter) : FanSequenceExporter.SupportsPaced60(exporter);
        }
        if (capture.AutoStart && !paced)
            throw new InvalidOperationException("请更新蓝扇配套整理工具，或选择「立即录一段」用当前版本录制。");
        capture.Fan = await FanSequenceBridge.RecordAsync(session, Requested,
            cancellation, paced, report => capture.RawIndex = report, capture.AutoStart, Progress, () => capture.CancelRequested,
            capture.ManualStop, () => capture.StopRequested, count)
            .ConfigureAwait(false);
    }

    private void Update(IFramework _)
    {
        PollShortcut();
        UpdatePresetVerification();
        PollRendererFrame();
        UpdateReview();
        UpdateSavedDrawReview();
        UpdateEditorGround();
        UpdateStandin();
        UpdatePlayback();
        UpdatePreviewCamera();
        UpdateBatch();
        SampleShot();
        if (job is not { Work.IsCompleted: true } done) return;
        job = null;
        result = done;
        output = null;
        try
        {
            output = done.Work.GetAwaiter().GetResult();
            string? captureStatus = done.Fan?.Status ?? done.TowerTake?.Status;
            if (done.ManualStop && done.CanExport)
            {
                int frames = done.Fan?.FrameCount ?? done.TowerTake!.FrameCount;
                string? reason = done.Fan?.StopReason ?? done.TowerTake?.StopReason;
                status = frames == 0 ? "录制已结束，未取得可回看的帧。请重新录制。" :
                    reason == "limit" ? $"达到录制上限，已保存 {frames} 帧。" : $"已读取 {frames} 帧原始录制。";
                if (frames > 0)
                {
                    open = true;
                    StartReview(done);
                }
            }
            else if (output != null)
            {
                string effect = done.Tower ? "分摊塔" : "蓝扇";
                string material = captureStatus == "fan_draw_budget_exhausted" ? "的可用片段" : "";
                status = done.Tower && !done.HasImporter
                    ? "已整理分摊塔素材。此版整理器需要手动导入。打开素材目录，按使用说明将两组 EXR 序列叠加在底图上。"
                    : $"已整理{effect}{material}。打开素材目录，在 AE 的「文件 → 脚本 → 运行脚本文件」选择「{(done.Tower ? TowerSequence.Importer : FanSequenceExporter.Importer)}」。";
            }
            else if (done.CanExport)
                status = "原始录制已保存。请在插件目录补齐对应的整理工具，再点「重试整理」。";
            else
            {
                status = IncompleteNotice(done.Tower, captureStatus);
                done.Detail = captureStatus;
            }
        }
        catch (Exception error)
        {
            bool indexAvailable = File.Exists(done.RawIndex);
            string detail = error.GetBaseException().Message;
            done.Detail = detail;
            if (done.CanExport && (detail.Contains("No whole fan cycle", StringComparison.OrdinalIgnoreCase) ||
                detail.Contains("no qualifying native fan draws", StringComparison.OrdinalIgnoreCase) ||
                detail.Contains("no bracketed, uncropped cast", StringComparison.OrdinalIgnoreCase)))
            {
                status = "原始录制已保存，但没有找到一轮完整蓝扇。请等空场再准备录制，施放一次并保持机位直到蓝扇消失。";
                done.RetryUseful = false;
            }
            else if (done.CanExport)
                status = "AE 素材整理失败，原始录制已保留。在「更多操作」查看错误详情，修正后点「重试整理」。";
            else if (error is InvalidOperationException or InvalidDataException && detail.Length < 240 &&
                detail.Any(c => c >= '\u4e00' && c <= '\u9fff') && !detail.Contains(":\\"))
                status = detail;
            else if (indexAvailable)
                status = "原始索引未通过检查。请确认选中同一次录制的索引，并将它和全部逐帧文件放在一起。详情见「更多操作」。";
            else if (done.FromSavedRecording)
                status = "无法读取所选录制。请重新选择原始录制目录里的 draws 索引，并将它与本次逐帧文件放在一起。详情见「更多操作」。";
            else if (error is TimeoutException)
                status = "没有收到本次录制结果。请确认游戏仍在运行，查看「更多操作」中的详情后再试。";
            else
                status = "无法开始或完成本次操作。请在「更多操作」查看详情，确认采集扩展和录制目录可用后重试。";
            if (!indexAvailable) done.RawIndex = null;
            log.Warning(error, "VFX recording or export failed");
        }
    }

    private static string IncompleteNotice(bool tower, string? reason)
    {
        string effect = tower ? "m0119 分摊塔地面预览" : "蓝扇";
        return reason switch
        {
            "operation_trigger_timeout" => $"等待结束，2 分钟内没有识别到{effect}。请确认选对特效，再准备录制。",
            "operation_tower_no_matched_draws" => "这段画面没有识别到分摊塔。请单独播放 m0119 地面预览，再录一次。",
            "operation_tower_unconfirmed_group" => "记录到相似画面，但未确认完整的分摊塔绘制。请单独播放 m0119 地面预览，再录一次。",
            "operation_fan_no_neutral_preroll" or "operation_tower_no_neutral_preroll" =>
                $"镜头开始时{effect}已经出现。请等画面恢复空场，再准备录制。",
            "cancelled" => "本次录制已取消，可以重新准备录制。",
            "operation_unsupported_swapchain_size" => "当前游戏画幅超出采集范围。可将游戏分辨率调到 1920 × 1080 后重试。",
            _ => $"这次{effect}录制未完成。请在「更多操作」查看原因，回到空场后重新录制。",
        };
    }

    public void Dispose()
    {
        pi.UiBuilder.Draw -= Draw;
        savedDialogs.Reset();
        pi.UiBuilder.OpenMainUi -= Show;
        framework.Update -= Update;
        standinLeaving?.UnregisterAction();
        commands.RemoveHandler("/vfxrec");
        sceneProvider.UnregisterFunc();
        busyProvider.UnregisterFunc();
        lifetime.Cancel();
        CleanUpOnUnload();
        DisposeReview();
        DisposeRendererFrame();
        StopReplayReading();
        DisposePresetVerification();
        if (job is { } pending)
            _ = pending.Work.ContinueWith(task => { _ = task.Exception; lifetime.Dispose(); },
                CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        else lifetime.Dispose();
    }
}
