using System.Numerics;
using System.Security.Cryptography;
using Dalamud.Bindings.ImGui;
using RoundTableStudio;

namespace VfxRecorder;

// 0.8.0 (S7): pick one frame of a generic recording and save it as a transparent
// PNG. Opened below a finished recording or from the list of earlier ones; it
// needs the raw data (also archived), not the exported layers.
public sealed partial class Plugin
{
    private static readonly (string Id, string Label)[] StillBackings =
    [
        ("dark", "深色场地（默认，适合 XIVPlan）"), ("mid", "中等亮度"), ("light", "浅色"),
    ];
    private static readonly (int Longest, string Label)[] StillSizes = [(0, "录制时的大小"), (1024, "长边 1024"), (512, "长边 512"), (256, "长边 256")];

    private string? stillFolder;             // the export folder the panel is open for
    private string stillIndex = "";
    private Task<RecordingReview>? stillPreparing;
    private Task<GenericSequence.StillResult>? stillExporting;
    private RecordingReview? stillClip;
    private int stillFrame, stillBacking, stillSize;
    private string stillNotice = "";
    private string? stillFile;
    private bool StillBusy => stillPreparing is { IsCompleted: false } || stillExporting is { IsCompleted: false };

    private void DrawStillButton(string index, string folder, string id)
    {
        ImGui.BeginDisabled(StillBusy || IsBusy());
        if (ImGui.SmallButton((stillFolder == folder ? "收起静态图" : "导出静态图…") + "###still" + id)) ToggleStill(index, folder);
        ImGui.EndDisabled();
    }

    private void ToggleStill(string index, string folder)
    {
        bool close = stillFolder == folder;
        stillClip = null;
        stillFile = null;
        stillNotice = "";
        stillPreparing = null;
        stillExporting = null;   // finished (the button is off while it runs): never shown for another recording (S8)
        stillFolder = close ? null : folder;
        if (!close)
        {
            stillIndex = index;
            var assembly = pi.AssemblyLocation;
            var cancel = lifetime.Token;
            stillPreparing = Task.Run(() => RecordingReview.PrepareAsync(assembly, index,
                Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(index))), false, cancel), cancel);
        }
    }

    private void DrawStill(string folder)
    {
        if (stillFolder != folder) return;
        if (stillPreparing is { } preparing)
        {
            if (!preparing.IsCompleted)
            {
                WrappedPresetText("正在生成逐帧预览，录制较长时需要一会儿……");
                return;
            }
            stillPreparing = null;
            try
            {
                stillClip = preparing.GetAwaiter().GetResult();
                stillFrame = stillClip.Brightest;
            }
            catch (Exception e)
            {
                stillNotice = lifetime.IsCancellationRequested ? "" : "无法生成预览。" + ShortBurstFailure(e);
                if (!lifetime.IsCancellationRequested) log.Warning(e, "Still preview failed");
            }
        }
        if (stillExporting is { IsCompleted: true } exported)
        {
            stillExporting = null;
            try
            {
                var still = exported.GetAwaiter().GetResult();
                stillFile = still.File;
                stillNotice = still.Summary;
                // The panel's thumbnail is cached by file name: do not go on showing the old picture.
                if (still.Preview && genericOutput is { } shown && shown.Folder == folder)
                    Interlocked.CompareExchange(ref genericOutput,   // unless a newer recording took its place
                        shown with { Preview = null, PreviewNote = $"预览图已换成第 {still.Frame} 帧。" }, shown);
            }
            catch (Exception e) { stillNotice = lifetime.IsCancellationRequested ? "" : ShortBurstFailure(e); }
        }
        ImGui.Indent();
        if (stillClip is { } clip)
        {
            DrawScrubFrame(clip, stillFrame);
            ImGui.BeginDisabled(IsBusy());
            if (clip.Seconds.Length > 1) ImGui.SliderInt("选帧###stillFrame", ref stillFrame, 0, clip.Seconds.Length - 1);
            stillFrame = Math.Clamp(stillFrame, 0, clip.Seconds.Length - 1);
            if (ImGui.SmallButton("上一帧###stillPrevious") && stillFrame > 0) stillFrame--;
            ImGui.SameLine();
            if (ImGui.SmallButton("下一帧###stillNext") && stillFrame + 1 < clip.Seconds.Length) stillFrame++;
            ImGui.SameLine();
            if (ImGui.SmallButton("跳到最亮帧###stillBrightest")) stillFrame = clip.Brightest;
            ImGui.SetNextItemWidth(230);
            ImGui.Combo("主要放在什么底色上###stillBacking", ref stillBacking, string.Concat(StillBackings.Select(b => b.Label + "\0")));
            ImGui.SetNextItemWidth(230);
            ImGui.Combo("大小（不会放大）###stillSize", ref stillSize, string.Concat(StillSizes.Select(s => s.Label + "\0")));
            if (ImGui.Button("导出这一帧（透明 PNG）"))
            {
                var assembly = pi.AssemblyLocation;
                string index = stillIndex, backing = StillBackings[stillBacking].Id;
                int frame = stillFrame, longest = StillSizes[stillSize].Longest;
                stillNotice = "正在导出……";
                stillFile = null;
                stillExporting = Task.Run(() => GenericSequence.ExportStillAsync(assembly, index, folder, frame, backing, longest, lifetime.Token));
            }
            ImGui.SameLine();
            if (ImGui.Button("设为预览图"))
            {
                var assembly = pi.AssemblyLocation;
                string index = stillIndex, backing = StillBackings[stillBacking].Id;
                int frame = stillFrame;
                stillNotice = "正在更换预览图……";
                stillFile = null;
                stillExporting = Task.Run(() => GenericSequence.ExportStillAsync(assembly, index, folder, frame, backing, 0, lifetime.Token, preview: true));
            }
            if (ImGui.IsItemHovered()) ImGui.SetTooltip("用这一帧替换这条录制的预览图（录制时的大小）。静态图和视频不受影响。");
            ImGui.EndDisabled();
            WrappedPresetText("一张透明图只能在选定的底色附近接近原样，放到差别很大的底色上，发光部分会偏。做战术图素材请用正上方俯视的机位录制。");
        }
        if (stillNotice.Length > 0) WrappedPresetText(stillNotice);
        if (stillFile is { } file)
        {
            if (ImGui.SmallButton("打开所在目录###stillOpen")) OpenDirectory(Path.GetDirectoryName(file)!);
            ImGui.SameLine();
            if (ImGui.SmallButton("复制图片路径###stillCopy")) ImGui.SetClipboardText(file);
        }
        ImGui.Unindent();
    }

    // One cell of the preview sheets; also used by the older trim view.
    private void DrawScrubFrame(RecordingReview clip, int frame)
    {
        int cellCount = clip.Columns * clip.Rows;
        int local = frame % cellCount;
        string image = clip.ScrubSheets[frame / cellCount];
        if (reviewTextures.GetFromFile(image).TryGetWrap(out var texture, out var loadError))
        {
            var uv = new Vector2((float)(local % clip.Columns) / clip.Columns, (float)(local / clip.Columns) / clip.Rows);
            var uvEnd = uv + new Vector2(1f / clip.Columns, 1f / clip.Rows);
            float width = Math.Clamp(ImGui.GetContentRegionAvail().X, 24f, 360f);
            float aspect = (float)texture.Height * clip.Columns / (texture.Width * clip.Rows);
            ImGui.Image(texture.Handle, new Vector2(width, width * aspect), uv, uvEnd);
        }
        else ImGui.TextWrapped(loadError == null ? "正在加载缩略图…" : "无法显示缩略图，可打开关键帧总览。");
    }
}
