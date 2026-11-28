using Dalamud.Bindings.ImGui;
using Dalamud.Interface.ImGuiFileDialog;

namespace VfxRecorder;

public sealed partial class Plugin
{
    private readonly FileDialogManager savedDialogs = new();

    private void DrawSavedRecording()
    {
        if (ImGui.Button("整理已有录制…"))
            PickSavedRecording(false);
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("选择原始录制目录中的 draws JSON 文件，可重新生成或打开已有的 AE 素材。");
        ImGui.SameLine();
        if (ImGui.Button("预览并裁切已有录制…")) PickSavedRecording(true);
    }

    private void PickSavedRecording(bool edit)
    {
        savedDialogs.OpenFileDialog("选择原始录制索引", ".json", (bool selected, string path) =>
        {
            if (selected && !IsBusy()) BeginSavedRecording(path, edit);
        });
    }

    private void BeginSavedRecording(string path, bool edit)
    {
        ClearReview();
        var capture = new CaptureJob(false, "正在读取原始录制索引。") { FromSavedRecording = true };
        var assembly = pi.AssemblyLocation;
        var cancellation = lifetime.Token;
        job = capture;
        capture.Work = Task.Run(async () =>
        {
            var source = SavedRecording.Open(path);
            if (edit && source.Fan?.Request.Paced60 == false)
                throw new InvalidOperationException("这份早期中央采样录制支持原方式整理。请使用「整理已有录制」。");
            capture.Fan = source.Fan;
            capture.TowerTake = source.Tower;
            capture.RawIndex = path;
            capture.ManualStop = edit || source.Fan?.Request.ManualStop == true || source.Tower?.ManualStop == true;
            return await CaptureAsync(capture, assembly, 0, cancellation).ConfigureAwait(false);
        }, cancellation);
    }
}
