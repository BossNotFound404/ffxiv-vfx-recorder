using System.Numerics;
using Dalamud.Bindings.ImGui;

namespace VfxRecorder;

// 0.8.0: what the capture folder takes, and removing what no export needs. Nothing is removed that was not ticked and confirmed.
public sealed partial class Plugin
{
    private Task<string>? compactTask;       // compressing or cleaning, one at a time
    private CancellationTokenSource? compactStop;
    private bool compactCleans, compactRemoves;
    private string compactNotice = "";
    private string? compactFolder;
    private GenericSequence.Progress? compactProgress;
    private long compactReadTicks;

    private Task<GenericSequence.Space>? spaceScan;
    private GenericSequence.Space? space;
    private bool spaceFrames, spacePictures, spaceConfirm;

    private void ScanSpace()
    {
        spaceConfirm = false;
        if (!CaptureFolder(out string folder, out string problem)) { compactNotice = problem; return; }
        var assembly = pi.AssemblyLocation;
        spaceScan = Task.Run(() => GenericSequence.ScanSpaceAsync(assembly, folder, lifetime.Token));
    }

    private void StartFolderWork(bool cleans, Func<FileInfo, string, CancellationToken, Task<string>> work)
    {
        spaceConfirm = false;
        compactNotice = "";
        if (!CaptureFolder(out string folder, out compactNotice)) return;
        compactFolder = folder;
        (compactCleans, compactRemoves) = (cleans, false);
        var assembly = pi.AssemblyLocation;
        var stop = compactStop = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        compactTask = Task.Run(() => work(assembly, folder, stop.Token));
    }

    private void FinishFolderWork()
    {
        if (compactTask is not { IsCompleted: true } done) return;
        try { compactNotice = done.GetAwaiter().GetResult(); }
        catch (Exception e)
        {
            bool stopped = compactStop is { IsCancellationRequested: true };
            compactNotice = lifetime.IsCancellationRequested ? "" : !stopped ? ShortBurstFailure(e)
                : compactCleans ? "已停止。清理过的不能恢复，其余保持原样，可以随时接着清理。"
                : "已停止。压缩好的保留，其余保持原样，下次会接着压缩。";
            if (!stopped) log.Warning(e, "Capture folder work failed");
        }
        if (compactRemoves) FinishRemoval();
        compactStop?.Dispose();
        compactStop = null;
        compactTask = null;
        compactProgress = null;
        space = null;
        spaceFrames = spacePictures = false;
        if (!lifetime.IsCancellationRequested) ScanSpace();
    }

    private void DrawSpace()
    {
        if (compactTask != null)
        {
            DrawFolderWork();
            return;
        }
        if (spaceScan is { IsCompleted: true } scan)
        {
            spaceScan = null;
            try { space = scan.GetAwaiter().GetResult(); }
            catch (Exception e) { compactNotice = lifetime.IsCancellationRequested ? "" : "没有读到占用情况。" + ShortBurstFailure(e); }
        }
        if (!ImGui.CollapsingHeader("占用空间和清理###space")) { spaceConfirm = false; return; }
        if (compactNotice.Length > 0) WrappedPresetText(compactNotice);
        bool busy = IsBusy() || genericTrial != null || StillBusy;
        ImGui.BeginDisabled(spaceScan != null || compactTask != null);
        if (ImGui.SmallButton(spaceScan != null ? "正在读取……###spaceScan" : space == null ? "看看占了多少###spaceScan" : "重新读取###spaceScan")) ScanSpace();
        ImGui.EndDisabled();
        if (space is not { } s) return;

        ImGui.TextUnformatted($"录制的原始数据：{s.Archives.Count} 次，{GenericSequence.Megabytes(s.Archives.Bytes)}");
        WrappedPresetText("以后补导出其他格式要用到它，这里不会删。");
        if (s.Loose.Count > 0)
        {
            ImGui.TextUnformatted($"还没压缩的原始数据：{s.Loose.Count} 次，{GenericSequence.Megabytes(s.Loose.Bytes)}");
            ImGui.SameLine();
            ImGui.BeginDisabled(busy);
            if (ImGui.SmallButton("无损压缩")) StartFolderWork(false, GenericSequence.CompactFolderAsync);
            ImGui.EndDisabled();
            WrappedPresetText("压缩后约为原来的 30%，仍可重新导出。每次录制逐帧核对过才换掉原文件，中途停下不会丢数据。");
        }
        ImGui.Spacing();
        ImGui.TextUnformatted("可以清理的（成品都不受影响）");
        ImGui.BeginDisabled(busy);
        DrawSpaceChoice("验证特效时拍的单帧", s.Verification, "组", "验证完就用不到了。这次开游戏后拍的不算在内。", ref spaceFrames);
        DrawSpaceChoice("录制里核对用的参考画面", s.Diagnostics, "次录制",
            "只在排查「和游戏画面差多少」时用。去掉后仍可重新导出，结果一样。", ref spacePictures);
        if (shortcutSettings.ReferenceCapture)
            WrappedPresetText("现在每次录制都会再存参考画面。平时不需要，可以在「设置 › 诊断和旧功能」里关掉。");
        long chosen = (spaceFrames ? s.Verification.Bytes : 0) + (spacePictures ? s.Diagnostics.Bytes : 0);
        if (chosen == 0) spaceConfirm = false;
        if (!spaceConfirm)
        {
            ImGui.BeginDisabled(chosen == 0);
            if (ImGui.Button(chosen == 0 ? "清理选中的###spaceClean" : $"清理选中的（{GenericSequence.Megabytes(chosen)}）……###spaceClean")) spaceConfirm = true;
            ImGui.EndDisabled();
        }
        else
        {
            ImGui.TextColored(new Vector4(1f, 0.75f, 0.3f, 1f), $"将永久删除约 {GenericSequence.Megabytes(chosen)}，不进回收站，不能恢复。");
            if (ImGui.Button("确认删除"))
            {
                bool frames = spaceFrames, pictures = spacePictures;
                StartFolderWork(true, (assembly, folder, stop) => GenericSequence.CleanSpaceAsync(assembly, folder, frames, pictures, stop));
            }
            ImGui.SameLine();
            if (ImGui.Button("取消")) spaceConfirm = false;
        }
        ImGui.EndDisabled();
        if (s.Unreadable > 0) WrappedPresetText($"有 {s.Unreadable} 个压缩包读不出来，不会动它们。");
    }

    private void DrawSpaceChoice(string name, GenericSequence.SpaceItem item, string unit, string note, ref bool chosen)
    {
        if (item.Count == 0) { chosen = false; ImGui.TextDisabled($"{name}：没有"); return; }
        if (ImGui.Checkbox($"{name}：{item.Count} {unit}，{GenericSequence.Megabytes(item.Bytes)}###space{name}", ref chosen)) spaceConfirm = false;
        WrappedPresetText(note);
    }

    private void DrawFolderWork()
    {
        if (compactFolder is { } folder && Environment.TickCount64 - compactReadTicks > 250)
        {
            compactReadTicks = Environment.TickCount64;
            compactProgress = GenericSequence.ReadProgress(GenericSequence.CompactProgressPath(folder)) ?? compactProgress;
        }
        var p = compactProgress;
        ImGui.ProgressBar(p is { Total: > 0 } ? Math.Clamp(p.Done / (float)p.Total, 0, 1) : 0, new Vector2(-1, 0),
            p is not { Total: > 0 } ? "" : compactRemoves ? $"{p.Done}/{p.Total}" : compactCleans ? $"{(p.Phase == "diagnostics" ? "参考画面" : "验证单帧")} · {p.Done}/{p.Total}"
                : $"录制 {p.Phase.Split(' ')[0]} · {p.Done}/{p.Total}");
        if (compactRemoves) { WrappedPresetText("正在删除，完成后才能录制。"); return; }
        WrappedPresetText(compactCleans ? "正在清理，清理完才能录制。可以随时停止，录制和成品都不受影响。"
            : "正在无损压缩旧录制的原始数据，压缩完才能录制。可以随时停止或关闭游戏，下次会从中断处继续，不会丢失数据。");
        ImGui.BeginDisabled(compactStop is not { IsCancellationRequested: false });
        if (ImGui.SmallButton(compactStop is { IsCancellationRequested: true } ? "正在停止……###compactStop" : "停止###compactStop")) compactStop?.Cancel();
        ImGui.EndDisabled();
    }
}
