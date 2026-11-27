using System.Diagnostics;
using Dalamud.Bindings.ImGui;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Game.Command;
using Dalamud.Plugin;
using Dalamud.Plugin.Ipc;
using Dalamud.Plugin.Ipc.Exceptions;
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
    private readonly ICallGateProvider<bool> busyProvider;
    private readonly ICallGateProvider<bool> sceneProvider;
    private readonly ICallGateSubscriber<bool> studioTransition;
    private readonly CancellationTokenSource lifetime = new();
    private bool open;
    private bool towerByDuration = true;
    private float towerSeconds = 4;
    private int towerFrames = 240;
    private CaptureJob? job;
    private CaptureJob? result;
    private string status = "";
    private string? output;

    private sealed class CaptureJob(bool tower, string notice)
    {
        internal bool Tower { get; } = tower;
        internal volatile string Notice = notice;
        internal volatile string? RawIndex;
        internal volatile bool UsingScene;
        internal FanSequenceRecording? Fan;
        internal TowerRecording? TowerTake;
        internal Task<string?> Work = null!;
        internal bool CanExport => Fan?.CanExport == true || TowerTake?.CanExport == true;
    }

    public Plugin(IDalamudPluginInterface pi, ICommandManager commands, IClientState client, ICondition condition,
        IFramework framework, IPluginLog log)
    {
        this.pi = pi;
        this.commands = commands;
        this.client = client;
        this.condition = condition;
        this.framework = framework;
        this.log = log;
        studioTransition = pi.GetIpcSubscriber<bool>("RoundTableStudio.IsTransitioning");
        busyProvider = pi.GetIpcProvider<bool>("VfxRecorder.IsBusy");
        busyProvider.RegisterFunc(IsBusy);
        sceneProvider = pi.GetIpcProvider<bool>("VfxRecorder.IsUsingScene");
        sceneProvider.RegisterFunc(IsUsingScene);
        commands.AddHandler("/vfxrec", new CommandInfo((_, _) => Show()) { HelpMessage = "打开 VFX Recorder 特效录制面板。" });
        pi.UiBuilder.Draw += Draw;
        pi.UiBuilder.OpenMainUi += Show;
        framework.Update += Update;
    }

    private void Show() => open = true;

    private bool IsBusy() => job != null || RendererFrameBusy;

    private bool IsUsingScene() => job?.UsingScene == true || RendererFrameBusy;

    private bool StudioTransitioning()
    {
        if (!studioTransition.HasFunction) return false;
        try { return studioTransition.InvokeFunc(); }
        catch (IpcNotReadyError) { return false; }
    }

    private bool CanBegin() => !IsBusy() && client.IsLoggedIn &&
        !condition[ConditionFlag.BetweenAreas] && !condition[ConditionFlag.BetweenAreas51] && !StudioTransitioning();

    private void Draw()
    {
        if (!open) return;
        bool visible = ImGui.Begin("VFX Recorder / 特效录制", ref open);
        if (visible)
        {
            bool canBegin = CanBegin();
            ImGui.TextWrapped("先取景，看到采集请求已发出的提示后再施放蓝扇或播放 m0119 地面预览。");
            ImGui.BeginDisabled(!canBegin);
            if (ImGui.Button("录制蓝扇")) BeginCapture(false);

            ImGui.Separator();
            ImGui.TextUnformatted("m0119 分摊塔");
            if (ImGui.RadioButton("按时长", towerByDuration)) towerByDuration = true;
            ImGui.SameLine();
            if (ImGui.RadioButton("固定帧数", !towerByDuration)) towerByDuration = false;
            int count;
            if (towerByDuration)
            {
                if (ImGui.InputFloat("时长（秒）", ref towerSeconds, 0.5f, 1, "%.3f"))
                    towerSeconds = float.IsFinite(towerSeconds)
                        ? Math.Clamp(towerSeconds, (float)TowerSequence.MinFrames / TowerSequence.Fps,
                            (float)TowerSequence.MaxFrames / TowerSequence.Fps)
                        : 4;
                count = Math.Clamp((int)MathF.Round(towerSeconds * TowerSequence.Fps, MidpointRounding.AwayFromZero),
                    TowerSequence.MinFrames, TowerSequence.MaxFrames);
            }
            else
            {
                if (ImGui.InputInt("采样帧数", ref towerFrames))
                    towerFrames = Math.Clamp(towerFrames, TowerSequence.MinFrames, TowerSequence.MaxFrames);
                count = towerFrames;
            }
            ImGui.TextUnformatted(FormattableString.Invariant($"{count} 帧 · 60 Hz · {count / (double)TowerSequence.Fps:F3} 秒"));
            if (ImGui.Button("录制分摊塔")) BeginCapture(true, count);
            ImGui.EndDisabled();
            if (!client.IsLoggedIn) ImGui.TextWrapped("请先登录角色。");
            DrawResult();
            DrawRendererFrame();
        }
        ImGui.End();
    }

    private void DrawResult()
    {
        if (job is { } active)
        {
            ImGui.TextWrapped(active.Notice);
            return;
        }

        if (status.Length != 0) ImGui.TextWrapped(status);
        if (output is { } directory && ImGui.Button("打开 AE 素材目录")) OpenDirectory(directory);
        if (result?.RawIndex is { } rawIndex)
        {
            ImGui.TextWrapped(rawIndex);
            if (ImGui.Button("打开原始录制目录")) OpenDirectory(Path.GetDirectoryName(rawIndex)!);
            ImGui.SameLine();
            if (ImGui.Button("复制原始索引路径")) ImGui.SetClipboardText(rawIndex);
        }
        if (output == null && result is { CanExport: true } retry)
        {
            ImGui.BeginDisabled(IsBusy());
            if (ImGui.Button("重试整理 AE 序列")) BeginCapture(retry.Tower, retry: retry);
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
        if (IsBusy() || retry == null && !CanBegin()) return;
        var capture = new CaptureJob(tower, retry == null ? "正在查找本次游戏的采集信号。" : "正在重新整理 AE 序列。")
        {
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

        if (capture.TowerTake is { CanExport: true } tower)
        {
            string? exe = TowerSequence.ToolPath(assembly);
            if (exe == null) return null;
            capture.Notice = "原始录制已保存，正在整理分摊塔 AE 序列。";
            return await TowerSequence.ExportAsync(exe, tower, cancellation).ConfigureAwait(false);
        }
        if (capture.Fan is not { CanExport: true } fan) return null;

        string exporter = FanSequenceExporter.ToolPath(assembly);
        if (!File.Exists(exporter)) return null;
        capture.Notice = "原始录制已保存，正在整理蓝扇 AE 序列。";
        return await FanSequenceExporter.ExportAsync(exporter, fan, cancellation).ConfigureAwait(false);
    }

    private static async Task RecordAsync(CaptureJob capture, FileInfo assembly, int count, CancellationToken cancellation)
    {
        var session = FanSequenceBridge.CurrentSession();
        if (capture.Tower)
        {
            capture.TowerTake = await TowerSequence.RecordAsync(session, count, report =>
            {
                capture.RawIndex = report;
                capture.Notice = "已发出采集请求。现在播放 m0119 分摊塔地面预览，保持机位与站位。";
            }, cancellation).ConfigureAwait(false);
            return;
        }

        string exporter = FanSequenceExporter.ToolPath(assembly);
        capture.Fan = await FanSequenceBridge.RecordAsync(session,
            () => capture.Notice = "已发出采集请求。现在施放蓝扇，保持机位与站位。",
            cancellation, FanSequenceExporter.SupportsPaced60(exporter), report => capture.RawIndex = report)
            .ConfigureAwait(false);
    }

    private void Update(IFramework _)
    {
        PollRendererFrame();
        if (job is not { Work.IsCompleted: true } done) return;
        job = null;
        result = done;
        output = null;
        try
        {
            output = done.Work.GetAwaiter().GetResult();
            string? captureStatus = done.Fan?.Status ?? done.TowerTake?.Status;
            status = output == null
                ? done.CanExport ? "原始录制已保留。当前插件目录缺少对应的离线整理工具。"
                    : $"原始索引已保留，录制未完成（{captureStatus}）。"
                : done.Tower ? "分摊塔 AE 素材已整理，原始文件已保留。"
                    : captureStatus == "fan_draw_budget_exhausted"
                        ? $"已用有效片段整理蓝扇 AE 序列。使用 {FanSequenceExporter.Importer} 导入。"
                        : $"蓝扇 AE 序列已整理。使用 {FanSequenceExporter.Importer} 导入。";
        }
        catch (Exception error)
        {
            bool indexAvailable = File.Exists(done.RawIndex);
            status = done.CanExport
                ? $"AE 整理失败，原始录制已保留。{error.GetBaseException().Message}"
                : indexAvailable ? $"无法验证原始索引，文件已保留。{error.GetBaseException().Message}"
                    : $"录制未完成。{error.GetBaseException().Message}";
            if (!indexAvailable) done.RawIndex = null;
            log.Warning(error, "VFX recording or export failed");
        }
    }

    public void Dispose()
    {
        pi.UiBuilder.Draw -= Draw;
        pi.UiBuilder.OpenMainUi -= Show;
        framework.Update -= Update;
        commands.RemoveHandler("/vfxrec");
        sceneProvider.UnregisterFunc();
        busyProvider.UnregisterFunc();
        DisposeRendererFrame();
        lifetime.Cancel();
        if (job is { } pending)
            _ = pending.Work.ContinueWith(task => { _ = task.Exception; lifetime.Dispose(); },
                CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        else lifetime.Dispose();
    }
}
