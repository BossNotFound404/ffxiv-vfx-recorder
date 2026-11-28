using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Plugin.Services;

namespace VfxRecorder;

public sealed partial class Plugin
{
    private readonly ITextureProvider reviewTextures;
    private CaptureJob? reviewSource;
    private RecordingReview? review;
    private Task<RecordingReview>? preparingReview;
    private Task<string>? exportingRange;
    private int reviewFirst, reviewLast, reviewFrame, exportedFirst, exportedLast;
    private bool ReviewBusy => preparingReview != null || exportingRange != null;

    private void ClearReview()
    {
        review = null;
        reviewSource = null;
    }

    private void StartReview(CaptureJob take)
    {
        string? hash = take.Fan?.IndexSha256 ?? take.TowerTake?.IndexSha256;
        if (ReviewBusy || take.RawIndex is not { } index || hash == null) return;
        ClearReview();
        output = null;
        reviewSource = take;
        take.RetryUseful = false;
        var assembly = pi.AssemblyLocation;
        var cancel = lifetime.Token;
        status = "原始录制已保存。正在本机生成逐帧预览，可以移动角色。";
        preparingReview = Task.Run(() => RecordingReview.PrepareAsync(assembly, index, hash, take.Tower, cancel), cancel);
    }

    private void UpdateReview()
    {
        try
        {
            if (preparingReview is { IsCompleted: true } prepared)
            {
                preparingReview = null;
                review = prepared.GetAwaiter().GetResult();
                reviewFirst = review.SuggestedFirst;
                reviewLast = review.SuggestedLast;
                reviewFrame = review.Brightest;
                bool limit = (reviewSource?.Fan?.StopReason ?? reviewSource?.TowerTake?.StopReason) == "limit";
                status = limit ? "已达到本次帧数上限。请检查收尾，再导出所选片段。" : "预览已就绪。确认入点和出点后即可导出。";
            }
            if (exportingRange is { IsCompleted: true } exported)
            {
                exportingRange = null;
                output = exported.GetAwaiter().GetResult();
                status = $"已导出第 {exportedFirst} 至 {exportedLast} 帧。打开 AE 素材目录即可找到导入脚本。";
            }
        }
        catch (Exception ex)
        {
            string detail = ex.GetBaseException().Message;
            if (reviewSource != null) reviewSource.Detail = detail;
            log.Warning(ex, "Recording review or trim failed");
            status = review == null ? "未能生成预览，原始录制已保留。" : "所选片段导出失败，原始录制已保留。";
            status += " " + (detail.Length <= 220 ? detail : "请在「更多操作」查看错误详情。");
        }
    }

    private void DrawReview()
    {
        if (job != null) return;
        if (review is not { } clip)
        {
            if (!ReviewBusy && reviewSource != null && ImGui.Button("重新生成预览")) StartReview(reviewSource);
            return;
        }
        ImGui.Separator();
        ImGui.TextUnformatted($"裁切{(clip.Tower ? "分摊塔" : "蓝扇")} · 共 {clip.Seconds.Length} 个原始帧（从 0 计）");
        if (clip.Reason.Length > 0) ImGui.TextWrapped(clip.Reason);
        int cellCount = clip.Columns * clip.Rows;
        int local = reviewFrame % cellCount;
        string image = clip.ScrubSheets[reviewFrame / cellCount];
        if (reviewTextures.GetFromFile(image).TryGetWrap(out var texture, out var loadError))
        {
            var uv = new Vector2((float)(local % clip.Columns) / clip.Columns, (float)(local / clip.Columns) / clip.Rows);
            var uvEnd = uv + new Vector2(1f / clip.Columns, 1f / clip.Rows);
            float width = Math.Clamp(ImGui.GetContentRegionAvail().X, 24f, 360f);
            float aspect = (float)texture.Height * clip.Columns / (texture.Width * clip.Rows);
            ImGui.Image(texture.Handle, new Vector2(width, width * aspect), uv, uvEnd);
        }
        else ImGui.TextWrapped(loadError == null ? "正在加载缩略图…" : "无法显示缩略图，可打开关键帧总览。");

        ImGui.BeginDisabled(ReviewBusy);
        if (clip.Seconds.Length > 1)
            ImGui.SliderInt("预览帧", ref reviewFrame, 0, clip.Seconds.Length - 1);
        ImGui.TextUnformatted($"第 {reviewFrame} 帧 · {clip.Seconds[reviewFrame]:0.000} 秒 / 总时长 {clip.Duration:0.000} 秒");
        if (ImGui.Button("上一帧") && reviewFrame > 0) reviewFrame--;
        ImGui.SameLine();
        if (ImGui.Button("下一帧") && reviewFrame + 1 < clip.Seconds.Length) reviewFrame++;
        ImGui.SameLine();
        if (ImGui.Button("跳到最亮帧")) reviewFrame = clip.Brightest;
        if (ImGui.Button("设为入点")) { reviewFirst = reviewFrame; reviewLast = Math.Max(reviewLast, reviewFirst); }
        ImGui.SameLine();
        if (ImGui.Button("设为出点")) { reviewLast = reviewFrame; reviewFirst = Math.Min(reviewFirst, reviewLast); }
        ImGui.SameLine();
        if (ImGui.Button("恢复建议区间")) { reviewFirst = clip.SuggestedFirst; reviewLast = clip.SuggestedLast; }
        ImGui.TextUnformatted($"所选区间 {reviewFirst}–{reviewLast}（含首尾，共 {reviewLast - reviewFirst + 1} 个原始帧）");
        if (ImGui.Button("导出所选片段到 AE"))
        {
            var assembly = pi.AssemblyLocation;
            var cancel = lifetime.Token;
            int first = exportedFirst = reviewFirst;
            int last = exportedLast = reviewLast;
            output = null;
            status = $"正在本机整理第 {first} 至 {last} 帧的 AE 素材。";
            exportingRange = Task.Run(() => clip.ExportAsync(assembly, first, last, cancel), cancel);
        }
        ImGui.SameLine();
        if (ImGui.Button("打开关键帧总览")) OpenDirectory(clip.Image);
        ImGui.EndDisabled();
    }

    private void DisposeReview()
    {
        foreach (Task? task in new Task?[] { preparingReview, exportingRange, drawReviewTask })
            if (task != null) _ = task.ContinueWith(t => { _ = t.Exception; },
                CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        ClearReview();
    }
}
