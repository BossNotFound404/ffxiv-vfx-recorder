using System.Diagnostics;
using Dalamud.Bindings.ImGui;
using RoundTableStudio;

namespace VfxRecorder;

public sealed partial class Plugin
{
    private readonly CancellationTokenSource renderDocLifetime = new();
    private Task<string>? renderDocCapture;
    private string? renderDocOutput;
    private string renderDocNotice = "";

    private bool RendererFrameBusy => renderDocCapture != null;

    private void DrawRendererFrame()
    {
        if (!ImGui.TreeNode("RenderDoc 单帧（实验）")) return;
        if (RenderDocFrameCapture.IsAvailable())
        {
            ImGui.BeginDisabled(!CanBegin());
            if (ImGui.Button("记录一帧游戏绘制") && CanBegin())
            {
                renderDocOutput = null;
                renderDocNotice = "正在等待 RenderDoc 保存这一帧。";
                renderDocCapture = RenderDocFrameCapture.CaptureAsync(renderDocLifetime.Token);
            }
            ImGui.EndDisabled();
        }
        else ImGui.TextWrapped("本次游戏会话未加载 RenderDoc。");
        if (renderDocNotice.Length != 0) ImGui.TextWrapped(renderDocNotice);
        if (renderDocOutput is { } path && ImGui.Button("打开绘制帧目录"))
        {
            try { Process.Start(new ProcessStartInfo(Path.GetDirectoryName(path)!) { UseShellExecute = true }); }
            catch (Exception ex) { renderDocNotice = ex.GetBaseException().Message; }
        }
        ImGui.TreePop();
    }

    private void PollRendererFrame()
    {
        if (renderDocCapture is not { IsCompleted: true } completed) return;
        renderDocCapture = null;
        try
        {
            renderDocOutput = completed.GetAwaiter().GetResult();
            renderDocNotice = $"已保存 {Path.GetFileName(renderDocOutput)}";
        }
        catch (Exception ex) { renderDocNotice = ex.GetBaseException().Message; }
    }

    private void DisposeRendererFrame()
    {
        renderDocLifetime.Cancel();
        if (renderDocCapture is { } capture)
            _ = capture.ContinueWith(task => { _ = task.Exception; renderDocLifetime.Dispose(); },
                CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        else renderDocLifetime.Dispose();
    }
}
