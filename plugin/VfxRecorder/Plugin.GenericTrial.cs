using System.Diagnostics;
using System.Runtime.InteropServices;
using Dalamud.Bindings.ImGui;
using RoundTableStudio;

namespace VfxRecorder;

// Whole-viewport generic recording of the draws found by the latest
// same-session preset verification (0.5.0+). 0.6: this is the main recording
// path (steps 3-5), with recording/export progress, a free-memory check before
// recording and the EXR/raw-data size options.
public sealed partial class Plugin
{
    private sealed record GenericOutput(Guid RunId, string Folder, int Frames, int[] Mismatch, long ImageBytes, double Seconds, string RawNote);
    private sealed class GenericTrial(Guid runId, FanProbeSession session, string[] keys, int frames, CancellationToken lifetimeToken)
    {
        internal readonly Guid RunId = runId;
        internal readonly FanProbeSession Session = session;
        internal readonly string[] Keys = keys;
        internal readonly int Frames = frames;
        internal readonly CancellationTokenSource Stop = CancellationTokenSource.CreateLinkedTokenSource(lifetimeToken);
        internal readonly Stopwatch Clock = new();
        internal Task<GenericOutput> Work = null!;
        internal volatile bool Recording, Exporting, SaveRequested;
        internal volatile string? ProgressFile;
        internal GenericSequence.Progress? Progress;
        internal long ProgressReadTicks;
    }

    private volatile GenericTrial? genericTrial;
    private volatile GenericOutput? genericOutput;
    private (Guid RunId, GenericSequence.Plan Plan)? genericPlan;
    private string genericNotice = "";
    private HashSet<string> genericChecked = [];
    private float genericSeconds = GenericSequence.DefaultFrames / 60f;
    private int genericStart, genericCancel;

    // 0.6.1: cropped EXR data windows import into AE with opaque black outside
    // the window (a black mask on the Multiply layer), so the panel always
    // writes full-frame layers. --no-crop stays the CLI default path as well.
    private GenericSequence.ExportOptions GenericExportOptions() => new(
        shortcutSettings.ExrHalf, false, shortcutSettings.ExportCoverage,
        (GenericSequence.AfterExport)Math.Clamp(shortcutSettings.RawAfterExport, 0, 2));

    private static void StepTitle(int step, string title)
    {
        ImGui.Separator();
        ImGui.TextColored(new System.Numerics.Vector4(0.55f, 0.8f, 1f, 1f), $"步骤 {step} · {title}");
    }

    private bool DrawGenericTrial()
    {
        if (genericTrial is not { } trial) return false;
        StepTitle(trial.Exporting ? 5 : 4, trial.Exporting ? "导出" : "录制");
        if (trial.Exporting)
        {
            if (trial.ProgressFile is { } file && Environment.TickCount64 - trial.ProgressReadTicks > 250)
            {
                trial.ProgressReadTicks = Environment.TickCount64;
                trial.Progress = GenericSequence.ReadProgress(file) ?? trial.Progress;
            }
            var p = trial.Progress;
            string phase = p?.Phase switch
            {
                "export" => "正在整理 EXR 序列",
                "compress" => "正在无损压缩原始数据",
                "verify" => "正在逐帧核对压缩结果",
                _ => "正在准备导出",
            };
            float fraction = p is { Total: > 0 } ? Math.Clamp(p.Done / (float)p.Total, 0, 1) : 0;
            ImGui.ProgressBar(fraction, new System.Numerics.Vector2(-1, 0), p is { Total: > 0 } ? $"{p.Done}/{p.Total}" : "");
            WrappedPresetText($"{phase}……录制已结束，可以移动镜头。");
            return true;
        }
        if (trial.Recording)
        {
            float limit = trial.Frames / 60f, elapsed = (float)trial.Clock.Elapsed.TotalSeconds;
            ImGui.ProgressBar(Math.Clamp(elapsed / limit, 0, 1), new System.Numerics.Vector2(-1, 0),
                FormattableString.Invariant($"{Math.Min(elapsed, limit):0.0} / {limit:0.0} 秒"));
            WrappedPresetText(trial.SaveRequested ? "正在停止并保存……" : "正在录制。播放特效，录够后点「停止并保存」；到达最长秒数会自动停止。");
        }
        else WrappedPresetText("正在向采集扩展发送录制请求……");
        if (trial.Recording && !trial.SaveRequested && ImGui.Button("停止并保存")) trial.SaveRequested = true;
        ImGui.SameLine();
        if (ImGui.Button("取消录制")) Interlocked.Exchange(ref genericCancel, 1);
        return true;
    }

    private void DrawGenericOffer(VerifyTarget target, VerifyReceipt receipt)
    {
        if (genericPlan is not { } plan || plan.RunId != receipt.RunId)
        {
            try
            {
                genericPlan = (receipt.RunId, GenericSequence.Collect(target.Report(receipt.RunId), target.Session));
                genericChecked = genericPlan.Value.Plan.Defaults().ToHashSet();
                genericNotice = "";
            }
            catch (Exception e)
            {
                genericPlan = null;
                if (genericNotice.Length == 0) genericNotice = ShortBurstFailure(e);
                StepTitle(3, "选择要录的绘制");
                WrappedPresetText(genericNotice);
                return;
            }
            plan = genericPlan.Value;
        }
        var candidates = plan.Plan.Keys;
        StepTitle(3, $"选择要录的绘制（已选 {genericChecked.Count} / 候选 {candidates.Length}）");
        WrappedPresetText("默认勾选所有完整混合的绘制，包括只在 1 张样本里出现的短暂部分。在实际场景中测试时，若其中混入了别的特效（例如他人技能），请取消勾选。" +
            "不混合或只写部分颜色通道的多半是特效灯光重新照亮的场景，默认不勾，勾上会把原地面带进图层。最多 16 个。");
        if (ImGui.TreeNode($"查看或修改候选（已选 {genericChecked.Count}）###genericKeys"))
        {
            foreach (var key in candidates)
            {
                bool on = genericChecked.Contains(key.Key);
                ImGui.BeginDisabled(!on && genericChecked.Count >= GenericSequence.MaxKeys);
                if (ImGui.Checkbox(key.Label + "###" + key.Key, ref on))
                {
                    if (on) genericChecked.Add(key.Key); else genericChecked.Remove(key.Key);
                }
                ImGui.EndDisabled();
            }
            if (ImGui.SmallButton("恢复默认勾选")) genericChecked = plan.Plan.Defaults().ToHashSet();
            ImGui.TreePop();
        }

        StepTitle(4, "录制");
        ImGui.SetNextItemWidth(160);
        ImGui.SliderFloat("最长秒数", ref genericSeconds, 1f, GenericSequence.MaxFrames / 60f, "%.1f");
        if (MemoryWarning() is { } warning) WrappedPresetText(warning);
        string[] keys = candidates.Where(k => genericChecked.Contains(k.Key)).Select(k => k.Key).ToArray();
        if (genericNotice.Length > 0) WrappedPresetText(genericNotice);
        ImGui.BeginDisabled(keys.Length == 0 || !CanBegin());
        if (ImGui.Button($"开始录制（{keys.Length} 组绘制）")) Interlocked.Exchange(ref genericStart, 1);
        ImGui.EndDisabled();
        DrawExportOptions();

        if (genericOutput is { } output && output.RunId == receipt.RunId)
        {
            StepTitle(5, "导出完成");
            string check = output.Mismatch.Length == 0 ? "灰底自检全部通过。"
                : $"灰底自检有 {output.Mismatch.Length} 帧不符合相乘 + 相加模型（见 sequence.json 的 affineMismatchSourceFrames）。";
            string size = output.ImageBytes > 0 ? $"EXR 共 {GenericSequence.Megabytes(output.ImageBytes)}，" : "";
            WrappedPresetText($"已导出 {output.Frames} 帧相乘、相加 EXR 序列，{size}用时 {output.Seconds:0} 秒。{check}{output.RawNote}");
            WrappedPresetText($"下一步：在 AE 中选「文件 › 脚本 › 运行脚本文件」，运行导出目录里的「{GenericSequence.Importer}」。");
            if (ImGui.SmallButton("打开 AE 素材目录")) OpenDirectory(output.Folder);
            ImGui.SameLine();
            if (ImGui.SmallButton("复制导入脚本路径")) ImGui.SetClipboardText(Path.Combine(output.Folder, GenericSequence.Importer));
        }
    }

    private void DrawExportOptions()
    {
        if (!ImGui.TreeNode("导出设置###genericExport")) return;
        bool changed = false;
        bool half = shortcutSettings.ExrHalf, coverage = shortcutSettings.ExportCoverage;
        changed |= ImGui.Checkbox("半精度 EXR（体积约为 32 位的 1/3，相乘层误差约 1/4000）", ref half);
        changed |= ImGui.Checkbox("另存遮挡预览 PNG（coverage，仅查看用）", ref coverage);
        int raw = Math.Clamp(shortcutSettings.RawAfterExport, 0, 2);
        ImGui.TextUnformatted("导出成功后，原始数据：");
        changed |= ImGui.RadioButton("无损压缩并保留（可重新导出）", ref raw, (int)GenericSequence.AfterExport.Pack);
        changed |= ImGui.RadioButton("保持不压缩", ref raw, (int)GenericSequence.AfterExport.Keep);
        changed |= ImGui.RadioButton("删除（之后无法重新导出）", ref raw, (int)GenericSequence.AfterExport.Delete);
        if (changed)
        {
            shortcutSettings.ExrHalf = half;
            shortcutSettings.ExportCoverage = coverage;
            shortcutSettings.RawAfterExport = raw;
            pi.SavePluginConfig(shortcutSettings);
        }
        ImGui.TreePop();
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryStatus
    {
        public uint Length, Load;
        public ulong TotalPhys, AvailPhys, TotalPageFile, AvailPageFile, TotalVirtual, AvailVirtual, AvailExtendedVirtual;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GlobalMemoryStatusEx(ref MemoryStatus status);

    private long memoryCheckedTicks;
    private string? memoryWarning;

    // The native writer keeps max(2 GiB, 1/8 of RAM) plus its GPU staging
    // (well under 1 GiB at 2560x1440) in reserve and refuses to start below
    // that. Warn before recording instead.
    private string? MemoryWarning()
    {
        if (Environment.TickCount64 - memoryCheckedTicks < 1000) return memoryWarning;
        memoryCheckedTicks = Environment.TickCount64;
        var status = new MemoryStatus { Length = (uint)Marshal.SizeOf<MemoryStatus>() };
        if (!GlobalMemoryStatusEx(ref status)) return memoryWarning = null;
        ulong reserve = Math.Max(2UL << 30, status.TotalPhys / 8) + (1UL << 30);
        return memoryWarning = status.AvailPhys >= reserve ? null : FormattableString.Invariant(
            $"可用内存只有 {status.AvailPhys / (double)(1UL << 30):0.0} GB，录制可能无法开始。请先关闭 After Effects 等占用大量内存的程序（建议至少 {reserve / (double)(1UL << 30):0} GB 可用）。");
    }

    private static string GenericFailure(Exception e)
    {
        string message = ShortBurstFailure(e);
        return message.Contains("operation_insufficient_memory_reserve", StringComparison.Ordinal)
            ? "可用内存不足，采集扩展没有开始录制。请关闭 After Effects 等占用大量内存的程序后再录。"
            : message;
    }

    private Task<string>? compactTask;
    private string compactNotice = "";
    private bool compactConfirm;
    private string? compactFolder;
    private GenericSequence.Progress? compactProgress;
    private long compactReadTicks;

    // 0.6: archive raw frames of recordings made before 0.6 (lossless, resumable, reversible).
    private void DrawCompactRecordings()
    {
        ImGui.Separator();
        ImGui.TextUnformatted("整理旧录制");
        if (compactTask is { } task)
        {
            if (!task.IsCompleted)
            {
                if (compactFolder is { } folder && Environment.TickCount64 - compactReadTicks > 250)
                {
                    compactReadTicks = Environment.TickCount64;
                    compactProgress = GenericSequence.ReadProgress(GenericSequence.CompactProgressPath(folder)) ?? compactProgress;
                }
                var p = compactProgress;
                ImGui.ProgressBar(p is { Total: > 0 } ? Math.Clamp(p.Done / (float)p.Total, 0, 1) : 0, new System.Numerics.Vector2(-1, 0),
                    p is { Total: > 0 } ? $"录制 {p.Phase.Split(' ')[0]} · {p.Done}/{p.Total}" : "");
                WrappedPresetText("正在无损压缩旧录制的原始数据。可以中途关闭游戏，下次会从中断处继续，不会丢失数据。");
                return;
            }
        }
        WrappedPresetText("把采集目录里已有录制的原始帧无损压缩（约为原来的 30%），之后仍可重新导出。" +
            "每次录制先完整写入并逐帧核对，通过后才删除原文件；中途中断不会丢数据。");
        if (compactNotice.Length > 0) WrappedPresetText(compactNotice);
        ImGui.BeginDisabled(IsBusy());
        if (!compactConfirm)
        {
            if (ImGui.SmallButton("压缩旧录制的原始数据……")) compactConfirm = true;
        }
        else
        {
            if (ImGui.SmallButton("确认开始压缩"))
            {
                compactConfirm = false;
                compactNotice = "";
                var folder = FanSequenceBridge.CurrentSession().Directory;
                compactFolder = folder;
                var assembly = pi.AssemblyLocation;
                compactTask = Task.Run(() => GenericSequence.CompactFolderAsync(assembly, folder, lifetime.Token));
            }
            ImGui.SameLine();
            if (ImGui.SmallButton("取消")) compactConfirm = false;
        }
        ImGui.EndDisabled();
    }

    private bool UpdateGenericTrial()
    {
        if (compactTask is { IsCompleted: true } compacted)
        {
            try { compactNotice = compacted.GetAwaiter().GetResult(); }
            catch (Exception e)
            {
                compactNotice = lifetime.IsCancellationRequested ? "" : ShortBurstFailure(e);
                if (!lifetime.IsCancellationRequested) log.Warning(e, "Raw compaction failed");
            }
            compactTask = null;
            compactProgress = null;
        }
        if (genericTrial is { } trial)
        {
            if (Interlocked.Exchange(ref genericCancel, 0) != 0 && !trial.Stop.IsCancellationRequested) trial.Stop.Cancel();
            if (!trial.Work.IsCompleted) return true;
            try
            {
                genericOutput = trial.Work.GetAwaiter().GetResult();
                genericNotice = "";
            }
            catch (Exception e)
            {
                genericNotice = trial.Stop.IsCancellationRequested ? "已取消录制。" : "录制或导出未完成。" + GenericFailure(e);
                if (!trial.Stop.IsCancellationRequested) log.Warning(e, "Generic recording failed");
            }
            trial.Stop.Dispose();
            genericTrial = null;
            return false;
        }
        if (Interlocked.Exchange(ref genericStart, 0) == 0) return false;
        try
        {
            var target = verificationTarget ?? throw new InvalidOperationException("请先完成一次验证。");
            var receipt = target.Last ?? throw new InvalidOperationException("请先完成一次验证。");
            if (genericPlan is not { } plan || plan.RunId != receipt.RunId || !CanBegin())
                throw new InvalidOperationException("验证结果已变化，请重新打开预设。");
            if (FanSequenceBridge.CurrentSession() != target.Session)
                throw new InvalidOperationException("当前游戏进程或采集目录已改变，请在本次登录中重新验证。");
            string[] keys = plan.Plan.Keys.Where(k => genericChecked.Contains(k.Key)).Select(k => k.Key)
                .Take(GenericSequence.MaxKeys).ToArray();
            if (keys.Length == 0) throw new InvalidOperationException("请至少勾选一个候选标识。");
            int frames = Math.Clamp((int)MathF.Round(genericSeconds * 60), 2, GenericSequence.MaxFrames);
            var next = new GenericTrial(receipt.RunId, target.Session, keys, frames, lifetime.Token);
            var assembly = pi.AssemblyLocation;
            var options = GenericExportOptions();
            next.Work = Task.Run(async () =>
            {
                var take = await GenericSequence.RecordAsync(next.Session, next.Keys, next.Frames, next.Stop.Token,
                    () => next.SaveRequested, () => { next.Clock.Start(); next.Recording = true; }).ConfigureAwait(false);
                next.ProgressFile = GenericSequence.ProgressPath(take);
                next.Exporting = true;
                var result = await GenericSequence.ExportAsync(assembly, take, options, next.Stop.Token).ConfigureAwait(false);
                return new GenericOutput(next.RunId, result.Folder, take.Frames, take.AffineMismatchFrames,
                    result.ImageBytes, result.Seconds, result.RawNote);
            });
            genericNotice = "";
            genericTrial = next;
            return true;
        }
        catch (Exception e)
        {
            genericNotice = GenericFailure(e);
            return false;
        }
    }
}
