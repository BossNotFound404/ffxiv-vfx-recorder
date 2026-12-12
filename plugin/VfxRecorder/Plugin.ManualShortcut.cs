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
}

public sealed partial class Plugin
{
    private readonly IKeyState keys;
    private readonly RecorderShortcutSettings shortcutSettings;
    private bool functionKeyDown;
    private bool shortcutFocused;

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
        ImGui.TextWrapped("也可把 /vfxrec toggle 放入游戏宏并绑定热键。分开操作可用 /vfxrec start fan、/vfxrec start tower 和 /vfxrec stop。");
    }

    private void PollShortcut()
    {
        if (!shortcutSettings.Enabled) return;
        var key = (VirtualKey)((int)VirtualKey.F9 + Math.Clamp(shortcutSettings.FunctionKey, 9, 12) - 9);
        if (!keys.IsVirtualKeyValid(key)) return;
        bool down = keys[key];
        bool focused = pi.UiBuilder.WindowHandlePtr != 0 && GetForegroundWindow() == pi.UiBuilder.WindowHandlePtr &&
            !ImGui.GetIO().WantTextInput;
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
            case ["start"]: StartManual(); break;
            case ["start", "fan"]: StartManual(false); break;
            case ["start", "tower"]: StartManual(true); break;
            case ["stop"]: RequestManualStop(); break;
            case ["toggle"]: ToggleManual(); break;
            default:
                status = "用法：/vfxrec start [fan|tower]、/vfxrec stop、/vfxrec toggle。";
                Show();
                break;
        }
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
        if (job is { ManualStop: true, UsingScene: true, CancelRequested: false } active)
            active.StopRequested = true;
        else if (!IsBusy())
        {
            status = "当前没有正在进行的手动录制。";
            Show();
        }
    }

    private void ToggleManual()
    {
        if (job != null) RequestManualStop();
        else StartManual();
    }
}
