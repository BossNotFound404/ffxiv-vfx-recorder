using Dalamud.Bindings.ImGui;

namespace VfxRecorder;

public sealed partial class Plugin
{
    private volatile Task<SavedDrawReview>? drawReviewTask;
    private SavedDrawReview? savedDrawReview;
    private string? drawReviewError;

    private void DrawSavedDrawReview()
    {
        ImGui.BeginDisabled(IsBusy());
        if (ImGui.Button("检查已有单条绘制…"))
            savedDialogs.OpenFileDialog("选择单条绘制的原始报告（draw_pair_rt0）", ".json", (bool selected, string path) =>
            {
                if (!selected || IsBusy()) return;
                var assembly = pi.AssemblyLocation;
                var cancellation = lifetime.Token;
                savedDrawReview = null;
                drawReviewError = null;
                drawReviewTask = Task.Run(() => SavedDrawReview.RunAsync(assembly, path, cancellation), cancellation);
            });
        ImGui.EndDisabled();
        if (ImGui.IsItemHovered()) ImGui.SetTooltip("读取原始 JSON 报告及同目录中的像素文件，检查这一帧里指定绘制的 RGB 合成。");
        if (drawReviewTask != null) WrappedPresetText("正在本机核对绘制前后的像素…");
        if (drawReviewError != null) WrappedPresetText(drawReviewError);
        if (savedDrawReview is not { } item) return;
        WrappedPresetText($"单条绘制 · {Path.GetFileName(item.Source)}");
        WrappedPresetText(item.Status switch
        {
            "complete" => "完整 · 原背景上的像素已全部复原，已保存这一次绘制的乘法和加法 EXR。换底效果待验证，完整动画仍需逐帧采集。",
            "partial" => "部分可恢复 · 仅部分像素满足恢复条件，本次只保存检查报告。",
            _ => "暂不支持 · 当前证据不足以导出本次绘制的图层。已保存检查报告。",
        });
        WrappedPresetText(item.TotalPixels > 0 ? $"有效像素 {item.ValidPixels:N0} / {item.TotalPixels:N0}" : "原报告未取得可检查的像素范围。");
        WrappedPresetText(item.Reason);
        if (ImGui.Button("打开单条绘制结果目录")) OpenDirectory(item.Folder);
    }

    private void UpdateSavedDrawReview()
    {
        if (drawReviewTask is not { IsCompleted: true } done) return;
        try { savedDrawReview = done.GetAwaiter().GetResult(); }
        catch (Exception ex)
        {
            log.Warning(ex, "Saved draw review failed");
            drawReviewError = $"逐绘制检查失败。{ex.GetBaseException().Message}";
        }
        finally { drawReviewTask = null; }
    }
}
