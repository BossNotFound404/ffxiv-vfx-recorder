using System.Reflection;
using Dalamud.Bindings.ImGui;
using Dalamud.Game.ClientState.Conditions;

namespace VfxRecorder;

public sealed partial class Plugin
{
    private int editorGroundRequested;
    private CaptureJob? editorGroundJob;
    private WeakReference<Assembly>? editorGroundAssembly;
    private volatile string editorGroundNotice = "";

    private void DrawEditorGroundAction()
    {
        ImGui.BeginDisabled(Volatile.Read(ref editorGroundRequested) != 0 || !CanBegin());
        if (ImGui.Button("播放分摊塔并录制")) Interlocked.Exchange(ref editorGroundRequested, 1);
        ImGui.EndDisabled();
        ImGui.TextWrapped("实验联动 · VFXEditor 1.9.4.6。采集开始后，在角色脚下播放一次 m0119。结束录制后可在编辑器中移除预览。");
        if (editorGroundNotice.Length != 0) ImGui.TextWrapped(editorGroundNotice);
    }

    private void UpdateEditorGround()
    {
        if (!framework.IsInFrameworkUpdateThread) return;
        if (Interlocked.Exchange(ref editorGroundRequested, 0) != 0)
        {
            if (!CanBegin() || !SelectedPresetCanRecord || !selectTower || captureMode != CaptureMode.Manual) return;
            try
            {
                var editor = EditorGroundPreview.FindLoaded(pi);
                EditorGroundPreview.Bind(editor).RequireEmpty();
                StartManual();
                if (job is { ManualStop: true, Tower: true } started)
                {
                    editorGroundNotice = "";
                    editorGroundAssembly = new(editor);
                    editorGroundJob = started;
                }
            }
            catch (Exception error) { ReportEditorGroundFailure(error); }
        }

        if (editorGroundJob is not { } capture) return;
        if (job != capture || !capture.UsingScene || capture.StopRequested || capture.CancelRequested ||
            capture.Work.IsCompleted || lifetime.IsCancellationRequested)
        {
            editorGroundJob = null;
            editorGroundAssembly = null;
            return;
        }
        if (!capture.ManualRecordingAcknowledged) return;

        // Consume the intent before invoking any editor method, including methods which may throw.
        var armedEditor = editorGroundAssembly;
        editorGroundJob = null;
        editorGroundAssembly = null;
        try
        {
            if (!client.IsLoggedIn || condition[ConditionFlag.BetweenAreas] || condition[ConditionFlag.BetweenAreas51] ||
                StudioTransitioning() || capture.RawIndex == null || File.Exists(capture.RawIndex))
                throw new InvalidOperationException("录制或场地状态已经改变。请等切场完成后重新开始。");
            var currentEditor = EditorGroundPreview.FindLoaded(pi);
            if (armedEditor == null || !armedEditor.TryGetTarget(out var original) || currentEditor != original)
                throw new InvalidOperationException("等待录制期间 VFXEditor 已重新加载。请重新开始联动。");
            EditorGroundPreview.Bind(currentEditor).Spawn();
            capture.Notice = "已在角色脚下播放分摊塔。拍到所需画面后点「停止并保存」。";
        }
        catch (Exception error)
        {
            capture.CancelRequested = true;
            ReportEditorGroundFailure(error);
        }
    }

    private void ReportEditorGroundFailure(Exception error)
    {
        editorGroundNotice = error is InvalidOperationException ? error.Message :
            "无法调用这个版本的 VFXEditor。请检查编辑器是否已启用，或用手动开始后自行播放。";
        log.Warning(error, "Could not start the optional VFXEditor m0119 ground preview");
    }
}
