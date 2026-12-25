using System.Runtime.InteropServices;
using Dalamud.Bindings.ImGui;
using Dalamud.Configuration;
using Dalamud.Game.ClientState.Keys;
using Dalamud.Plugin.Services;
using RoundTableStudio;

namespace VfxRecorder;

[Serializable]
internal sealed class RecorderShortcutSettings : IPluginConfiguration
{
    public int Version { get; set; } = 1;
    public bool Enabled { get; set; }
    public int FunctionKey { get; set; } = 9;
    // 0.6 export and verification settings.
    public bool ExrHalf { get; set; } = true;
    public bool ExrCrop { get; set; } // 0.6.1: unused by the panel (AE shows black outside a data window)
    public bool ExportCoverage { get; set; }
    public int RawAfterExport { get; set; } = 1; // 0 keep, 1 lossless archive, 2 delete
    public bool PixelChecks { get; set; }
    // 0.7 export formats (independent) and the ffmpeg location (empty = search automatically).
    public bool ExportH264 { get; set; } = true;
    public bool ExportProRes { get; set; }
    public bool ExportExr { get; set; }
    public string FfmpegPath { get; set; } = "";
    // 0.8.0-dev: also save the same-frame reference of the game's RT0 (manual takes only).
    public bool ReferenceCapture { get; set; }
    // Diagnostic: also the experimental rule C stage window.
    public bool ReferenceStageDiagnostic { get; set; }
    // Diagnostic: a reference on every frame until the budget runs out (short takes).
    public bool ReferenceContinuousDiagnostic { get; set; }
    // 0.8.0 (S7): the blue fan / tower recorders from before 0.6; generic recording replaces them.
    public bool ShowLegacyRecorder { get; set; }
    // S9: the brightest frame as a transparent picture in every export.
    public bool ExportPreview { get; set; } = true;
    public bool ExportSound { get; set; } = true;   // R8
    // S10: play the preset once when a take has started.
    public bool PlayOnRecord { get; set; } = true;
    // U3: play through VFXEditor instead of by the recorder itself.
    public bool PlayWithEditor { get; set; }
    // Where exports go; empty: 素材库 in the capture folder.
    public string LibraryFolder { get; set; } = "";
    // R9g: the longest take, in seconds.
    public float RecordSeconds { get; set; } = GenericSequence.DefaultFrames / 60f;
    // S11d: how solid a tether's stand-in is, for screen recordings that should not show it.
    public float StandinOpacity { get; set; } = 1;
}

public sealed partial class Plugin
{
    private readonly IKeyState keys;
    private readonly RecorderShortcutSettings shortcutSettings;
    private bool functionKeyDown;
    private bool shortcutFocused;
    // Whether a field of a plugin window takes the keys, and when that was seen. Nothing is drawn while the
    // game's interface is hidden: nobody types there then.
    private volatile bool typing;
    private long typingTicks;

    private void NoteTyping()
    {
        typing = ImGui.GetIO().WantTextInput;
        Volatile.Write(ref typingTicks, Environment.TickCount64);
    }

    [DllImport("user32.dll")]
    private static extern nint GetForegroundWindow();

    private static int ManualLimit(bool tower) => tower ? TowerSequence.MaxFrames : FanSequenceBridge.MaxFrames;

    private void DrawShortcutSettings()
    {
        bool enabled = shortcutSettings.Enabled;
        if (ImGui.Checkbox("启用录制快捷键", ref enabled))
        {
            shortcutSettings.Enabled = enabled;
            shortcutFocused = false;
            pi.SavePluginConfig(shortcutSettings);
        }
        if (enabled)
        {
            ImGui.SameLine();
            ImGui.SetNextItemWidth(150);
            int selection = Math.Clamp(shortcutSettings.FunctionKey, 9, 12) - 9;
            if (ImGui.Combo("##record-key", ref selection, "Ctrl+Shift+F9\0Ctrl+Shift+F10\0Ctrl+Shift+F11\0Ctrl+Shift+F12\0"))
            {
                shortcutSettings.FunctionKey = selection + 9;
                shortcutFocused = false;
                pi.SavePluginConfig(shortcutSettings);
            }
        }
        ImGui.TextWrapped("用当前勾选的绘制和最长秒数开始，再按一次停止并保存。每次启动游戏后要先在面板里验证一次。也可把 /vfxrec toggle 放进游戏宏；分开操作用 /vfxrec start 和 /vfxrec stop。一键录制时，停止键会保存已经录到的部分；批量录制时会停掉整个批量。隐藏游戏界面时快捷键照常有效。/vfxrec start fan 或 tower 会先切换到蓝扇或分摊塔；已经选中并验证过时直接开始。");
    }

    private string ShortcutSummary() => shortcutSettings.Enabled
        ? $"快捷键 Ctrl+Shift+F{Math.Clamp(shortcutSettings.FunctionKey, 9, 12)} 已启用：按一次开始，再按一次停止。在「设置」里修改。"
        : "录制快捷键和 /vfxrec 命令在「设置」里设置。";

    // Framework thread: the interface may be hidden during a take (R9g).
    private void PollShortcut()
    {
        if (!shortcutSettings.Enabled) return;
        var key = (VirtualKey)((int)VirtualKey.F9 + Math.Clamp(shortcutSettings.FunctionKey, 9, 12) - 9);
        if (!keys.IsVirtualKeyValid(key)) return;
        bool down = keys[key];
        bool focused = pi.UiBuilder.WindowHandlePtr != 0 && GetForegroundWindow() == pi.UiBuilder.WindowHandlePtr &&
            !(typing && Environment.TickCount64 - Volatile.Read(ref typingTicks) < 500);
        bool pressed = focused && shortcutFocused && down && !functionKeyDown;
        functionKeyDown = down;
        shortcutFocused = focused;
        if (pressed && keys[VirtualKey.CONTROL] && keys[VirtualKey.SHIFT] && !keys[VirtualKey.MENU])
            ToggleManual();
    }

    private void HandleCommand(string args)
    {
        var words = args.Trim().ToLowerInvariant().Split(' ', StringSplitOptions.RemoveEmptyEntries);
        switch (words)
        {
            case []: Show(); break;
            case ["start"]: StartGeneric(); break;
            case ["start", "fan"]: StartGeneric(false); break;
            case ["start", "tower"]: StartGeneric(true); break;
            case ["stop"]: RequestManualStop(); break;
            case ["toggle"]: ToggleManual(); break;
            default:
                SetShortcutNotice("用法：/vfxrec start [fan|tower]、/vfxrec stop、/vfxrec toggle。");
                Show();
                break;
        }
    }

    // S7: the hotkey and /vfxrec drive the generic recorder. Its plan (which draws) comes from this
    // login's verification, so they can only start what the panel has already prepared.
    private volatile string shortcutNotice = "";
    private long shortcutNoticeTicks;

    // A refusal stays on screen for a while even once a recording or verification
    // is under way, so a key press that did nothing is not silent (S8, astra 7.2).
    private void SetShortcutNotice(string text)
    {
        shortcutNoticeTicks = Environment.TickCount64;
        shortcutNotice = text;
    }

    private void StartGeneric(bool? tower = null)
    {
        Show();
        if (tower is bool wanted && pickedPreset?.Path != (wanted ? PresetLibrary.TowerPath : PresetLibrary.FanPath))
        {
            if (!IsBusy() && ChooseBuiltinPreset(wanted))
                SetShortcutNotice($"已选中{(wanted ? "分摊塔" : "蓝扇")}。请先在「手动步骤」里验证，完成后再开始录制。");
            return;
        }
        SetShortcutNotice(GenericStartProblem() ?? "");
        if (shortcutNotice.Length == 0) Interlocked.Exchange(ref genericStart, 1);
    }

    private string? GenericStartProblem(bool fromBatch = false)
    {
        if (fromBatch ? WorkBusy() : IsBusy()) return "当前还有操作没有结束，请稍后再开始录制。";
        if (!SceneReady()) return StudioFault ?? "请先登录并等切场完成，再开始录制。";
        if (pickedPreset is not { } preset) return "请先选择一个预设。";
        if (verificationTarget is not { Last: { } receipt } target || target.Path != preset.Path ||
            genericPlan is not { } plan || plan.RunId != receipt.RunId)
            return "请先在「手动步骤」里验证，再开始录制；也可以直接点「一键录制」。";
        if (TetherProblem(preset) is { } tether) return tether;
        return plan.Plan.Keys.Any(k => genericChecked.Contains(k.Key)) ? null : "请至少勾选一组要录的绘制。";
    }

    private void StartManual(bool? explicitTower = null)
    {
        if (!CanBegin())
        {
            if (!IsBusy())
                status = "请先登录并等切场完成，再开始录制。";
            Show();
            return;
        }
        if (explicitTower is bool tower && !ChooseBuiltinPreset(tower)) { Show(); return; }
        if (!SelectedPresetCanRecord)
        {
            status = "请选择一个本机已支持录制的预设。";
            Show();
            return;
        }
        captureMode = CaptureMode.Manual;
        Show();
        BeginCapture(selectTower, ManualLimit(selectTower));
    }

    private void RequestManualStop()
    {
        if (batch is { Finished: false } queue)
        {
            // One take cut short would count as recorded, and the batch would go on (R9g).
            if (OneTakeRunning && genericTrial is { Recording: true, Exporting: false } single) single.SaveRequested = true;   // the only one: kept
            else batchAction = queue.Stop;
            return;
        }
        if (Interlocked.Exchange(ref genericStart, 0) != 0)
        {
            // Asked for, but not carried out yet: nothing has been recorded (S9b).
            SetShortcutNotice("已取消，还没有开始录制。");
            return;
        }
        if (genericTrial is { } trial)
        {
            // Also while the native recorder has not confirmed the start yet: it stops
            // as soon as it has (S8, astra I04).
            if (!trial.Exporting) trial.SaveRequested = true;
            return;
        }
        if (job is { ManualStop: true, UsingScene: true, CancelRequested: false } active)
            active.StopRequested = true;
        else if (!IsBusy())
        {
            SetShortcutNotice("当前没有正在进行的录制。");
            Show();
        }
    }

    private void ToggleManual()
    {
        if (BatchActive || job != null || genericTrial != null || Volatile.Read(ref genericStart) != 0) RequestManualStop();
        else StartGeneric();
    }
}
