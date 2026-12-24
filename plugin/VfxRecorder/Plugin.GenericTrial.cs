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
    private sealed record GenericOutput(Guid RunId, string Index, string Folder, int Frames, int[] Mismatch, long ImageBytes, double Seconds, string RawNote,
        string[] Formats, string? VideoNote, bool RawKept, string? Preview, string? PreviewNote, string? Shot = null, string? Sound = null);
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
        internal volatile ShotLog? Shot;   // M1
        internal string EffectPath = "";
        internal bool NeedsTarget;
    }

    private volatile GenericTrial? genericTrial;
    private volatile GenericOutput? genericOutput;
    private (Guid RunId, GenericSequence.Plan Plan)? genericPlan;
    private string genericNotice = "";
    private HashSet<string> genericChecked = [];
    private float genericSeconds
    {
        get => float.IsFinite(shortcutSettings.RecordSeconds) ? Math.Clamp(shortcutSettings.RecordSeconds, 1f, GenericSequence.MaxFrames / 60f) : GenericSequence.DefaultFrames / 60f;
        set => shortcutSettings.RecordSeconds = value;
    }

    private void DrawSeconds(string label)
    {
        float seconds = genericSeconds;
        if (ImGui.SliderFloat(label, ref seconds, 1f, GenericSequence.MaxFrames / 60f, "%.1f")) genericSeconds = seconds;
        if (ImGui.IsItemDeactivatedAfterEdit()) pi.SavePluginConfig(shortcutSettings);
    }

    private int genericStart, genericCancel;
    private bool genericNotShown;   // the last take ended without the effect in it

    // 0.6.1: cropped EXR data windows import into AE with opaque black outside
    // the window (a black mask on the Multiply layer), so the panel always
    // writes full-frame layers. --no-crop stays the CLI default path as well.
    private GenericSequence.ExportOptions GenericExportOptions() => new(
        shortcutSettings.ExrHalf, false, shortcutSettings.ExportCoverage,
        (GenericSequence.AfterExport)Math.Clamp(shortcutSettings.RawAfterExport, 0, 2), ChosenFormats(), shortcutSettings.FfmpegPath,
        shortcutSettings.ExportPreview);

    private string[] ChosenFormats()
    {
        var list = new List<string>();
        if (shortcutSettings.ExportExr) list.Add("exr");
        if (shortcutSettings.ExportH264) list.Add("h264");
        if (shortcutSettings.ExportProRes) list.Add("prores");
        return list.Count > 0 ? list.ToArray() : ["h264"];
    }

    private static void StepTitle(int step, string title)
    {
        ImGui.Separator();
        ImGui.TextColored(new System.Numerics.Vector4(0.55f, 0.8f, 1f, 1f), $"步骤 {step} · {title}");
    }

    private bool DrawGenericTrial()
    {
        if (genericTrial is not { } trial) return false;
        StepTitle(trial.Exporting ? 4 : 3, trial.Exporting ? "导出" : "录制");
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
                "export" => "正在整理图层并编码",
                "video" => "正在核对视频",
                "preview" => "正在生成预览图",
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
                StepTitle(2, "选择要录的绘制");
                WrappedPresetText(genericNotice);
                return;
            }
            plan = genericPlan.Value;
        }
        var candidates = plan.Plan.Keys;
        StepTitle(2, $"选择要录的绘制（已选 {genericChecked.Count} / {GenericSequence.MaxKeys}；{plan.Plan.CountText}）");
        WrappedPresetText("默认勾选所有完整混合的绘制，包括只在 1 张样本里出现的短暂部分。在实际场景中测试时，若其中混入了别的特效（例如他人技能），请取消勾选。" +
            "不混合或只写部分颜色通道的多半是特效灯光重新照亮的场景，默认不勾，勾上会把原地面带进图层。勾得越多，录制时显卡负担越重。");
        if (plan.Plan.DefaultOverflowNotice is { } overflow) WrappedPresetText(overflow);
        if (plan.Plan.LightNotice is { } lights) WrappedPresetText(lights);
        if (ImGui.TreeNode($"查看或修改全部 {candidates.Length} 组候选（已选 {genericChecked.Count}）###genericKeys"))
        {
            // 0.7.1: every candidate is listed; long lists scroll inside the panel.
            bool scroll = candidates.Length > 20;
            if (scroll) ImGui.BeginChild("##genericKeyList", new System.Numerics.Vector2(-1, ImGui.GetTextLineHeightWithSpacing() * 16), true, ImGuiWindowFlags.None);
            foreach (var (title, group) in new[]
            {
                ("完整混合（默认勾选）", candidates.Where(k => k.Default).ToArray()),
                ("其他（不混合或只写部分通道，默认不勾）", candidates.Where(k => !k.Default).ToArray()),
            })
            {
                if (group.Length == 0) continue;
                ImGui.TextDisabled($"{title}：{group.Length} 组");
                foreach (var key in group)
                {
                    bool on = genericChecked.Contains(key.Key);
                    ImGui.BeginDisabled(key.Light || !on && genericChecked.Count >= GenericSequence.MaxKeys);
                    if (ImGui.Checkbox(key.Label + "###" + key.Key, ref on))
                    {
                        if (on) genericChecked.Add(key.Key); else genericChecked.Remove(key.Key);
                    }
                    ImGui.EndDisabled();
                }
            }
            if (scroll) ImGui.EndChild();
            if (ImGui.SmallButton("恢复默认勾选")) genericChecked = plan.Plan.Defaults().ToHashSet();
            ImGui.TreePop();
        }

        StepTitle(3, "录制");
        ImGui.SetNextItemWidth(160);
        DrawSeconds("最长秒数");
        if (MemoryWarning() is { } warning) WrappedPresetText(warning);
        string[] keys = candidates.Where(k => genericChecked.Contains(k.Key)).Select(k => k.Key).ToArray();
        if (genericNotice.Length > 0) WrappedPresetText(genericNotice);
        DrawLabWarning();
        ImGui.BeginDisabled(keys.Length == 0 || !CanBegin());
        if (ImGui.Button($"开始录制（{keys.Length} 组绘制）")) Interlocked.Exchange(ref genericStart, 1);
        ImGui.EndDisabled();
        ImGui.SameLine();
        DrawPlayOnRecord();
        if (shortcutSettings.PlayOnRecord && !CanPlay && editorSeen) ImGui.TextDisabled("没有可用的 VFXEditor：录制开始后请自己播放。");
        DrawExportSummary();
        ImGui.TextDisabled(ShortcutSummary());

        if (genericOutput is { } output && output.RunId == receipt.RunId)
        {
            StepTitle(4, "导出完成");
            DrawOutput(output);
        }
    }

    private void DrawPlayOnRecord()
    {
        bool playOnRecord = shortcutSettings.PlayOnRecord;
        if (ImGui.Checkbox("开始录制后自动播放一次", ref playOnRecord))
        {
            shortcutSettings.PlayOnRecord = playOnRecord;
            pi.SavePluginConfig(shortcutSettings);
        }
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("录制真正开始时，让 VFXEditor 按上面选的播放位置播放一次，开头不会漏掉。\n已经在循环播放时不再另放。需要 VFXEditor；用快捷键开始也一样。");
    }

    private void DrawOutput(GenericOutput output)
    {
        string check = output.Mismatch.Length == 0 ? "灰底自检全部通过。"
            : $"灰底自检有 {output.Mismatch.Length} 帧不符合相乘 + 相加模型（见 sequence.json 的 affineMismatchSourceFrames）。";
        string size = output.ImageBytes > 0 ? $"共 {GenericSequence.Megabytes(output.ImageBytes)}，" : "";
        string formats = string.Join("、", output.Formats.Select(GenericSequence.FormatName));
        WrappedPresetText($"已导出 {output.Frames} 帧相乘、相加图层（{formats}），{size}用时 {output.Seconds:0} 秒。{check}{output.RawNote}");
        if (output.VideoNote is { Length: > 0 } note) WrappedPresetText(note);
        WrappedPresetText("素材：" + Path.GetFileName(output.Folder));
        if (output.Preview is { } picture) DrawPreviewPicture(picture);
        if (output.PreviewNote is { Length: > 0 } previewNote) WrappedPresetText(previewNote);
        if (output.Shot is { Length: > 0 } shot) WrappedPresetText("拍摄记录：" + shot);
        if (output.Sound is { Length: > 0 } sound) WrappedPresetText("音效：" + sound);
        WrappedPresetText($"下一步：在 AE 中选「文件 › 脚本 › 运行脚本文件」，运行导出目录里的「{GenericSequence.Importer}」。" +
            "其他剪辑软件：把 03-video 里的 multiply 设为「正片叠底」、add 设为「相加」叠在画面上（见导入说明.txt）。");
        if (ImGui.SmallButton("打开 AE 素材目录")) OpenDirectory(output.Folder);
        ImGui.SameLine();
        if (ImGui.SmallButton("复制导入脚本路径")) ImGui.SetClipboardText(Path.Combine(output.Folder, GenericSequence.Importer));
        ImGui.SameLine();
        if (ImGui.SmallButton("在素材库中查看")) ShowInLibrary(output.Folder);
        if (output.RawKept || stillFolder == output.Folder)
        {
            ImGui.SameLine();
            DrawStillButton(output.Index, output.Folder, "Latest");
            DrawStill(output.Folder);
        }
    }

    private void DrawPreviewPicture(string file)
    {
        if (reviewTextures.GetFromFile(file).TryGetWrap(out var texture, out var error))
        {
            float scale = Math.Min(Math.Min(ImGui.GetContentRegionAvail().X, 240f) / texture.Width, 160f / texture.Height);
            ImGui.Image(texture.Handle, new System.Numerics.Vector2(texture.Width * scale, texture.Height * scale));
        }
        else if (error != null) ImGui.TextDisabled("无法显示预览图，可在素材目录里打开。");
    }

    private Task<GenericSequence.FfmpegInfo>? ffmpegCheck;
    private string ffmpegNotice = "";

    // Same-frame reference (0.8.0-dev), read by all three manual recorders. Shown in the export
    // settings of generic recordings and above the record button of the blue fan and the tower,
    // whose own export has none of the other settings. The caller saves when this returns true.
    private bool DrawReferenceOptions()
    {
        bool changed = false;
        bool reference = shortcutSettings.ReferenceCapture;
        if (ImGui.Checkbox("诊断：同时保存核对用参考画面（手动和批量都存，每条多占约 190 MB）", ref reference))
        {
            shortcutSettings.ReferenceCapture = reference;
            FanSequenceBridge.ReferenceRequested = reference;
            changed = true;
        }
        if (reference)
        {
            ImGui.Indent();
            WrappedPresetText("只用来核对录得准不准，导出素材用不到，平时可以关掉。");
            bool stage = shortcutSettings.ReferenceStageDiagnostic;
            if (ImGui.Checkbox("诊断：另存实验性阶段窗口", ref stage))
            {
                shortcutSettings.ReferenceStageDiagnostic = stage;
                FanSequenceBridge.StageRequested = stage;
                changed = true;
            }
            if (stage) WrappedPresetText("阶段窗口含场景绘制，不代表特效录全；文件更大。");
            bool continuous = shortcutSettings.ReferenceContinuousDiagnostic;
            if (ImGui.Checkbox("诊断：参考逐帧尝试", ref continuous))
            {
                shortcutSettings.ReferenceContinuousDiagnostic = continuous;
                FanSequenceBridge.ContinuousRequested = continuous;
                changed = true;
            }
            if (continuous) WrappedPresetText("只适合几秒的短段，用来找一闪而过的辉光；预算不足时会出现缺口。");
            else
                WrappedPresetText("参考按时间抽样：开头最多连续保留约 0.5 秒（实际长度受参考预算影响），之后按间隔抽样；两次参考之间的变化无法核对。");
            ImGui.Unindent();
        }
        return changed;
    }

    private long labCheckTicks = long.MinValue;
    private Task? labCheck;

    // Next to the record buttons of all three recorders. The ready marker is read in the
    // background every few seconds, so the warning is there before the first recording.
    private void DrawLabWarning()
    {
        long now = Environment.TickCount64;
        if (labCheck is not { IsCompleted: false } && client.IsLoggedIn && !IsBusy() && now - 5000 > labCheckTicks)
        {
            labCheckTicks = now;
            labCheck = Task.Run(FanSequenceBridge.RefreshTestFaults);
        }
        if (FanSequenceBridge.TestFaultsActive)
            ImGui.TextColored(new System.Numerics.Vector4(1f, 0.6f, 0.2f, 1f),
                "注意：采集扩展启用了实验室测试设置。\n这时录到的素材和参考不是正常录制，请勿用于成品。");
    }

    private void DrawExportOptions()
    {
        bool changed = false;
        bool h264 = shortcutSettings.ExportH264, prores = shortcutSettings.ExportProRes, exr = shortcutSettings.ExportExr;
        bool half = shortcutSettings.ExrHalf, coverage = shortcutSettings.ExportCoverage;
        ImGui.TextUnformatted("导出格式（可多选）：");
        changed |= ImGui.Checkbox("H.264 双视频（推荐：体积小，各种软件都能用）", ref h264);
        changed |= ImGui.Checkbox("ProRes 4444 双视频（与 EXR 观感相同，剪辑更流畅，体积较大）", ref prores);
        changed |= ImGui.Checkbox("EXR 序列（完整精度，体积最大）", ref exr);
        if (!h264 && !prores && !exr) h264 = true;
        if (exr)
        {
            ImGui.Indent();
            changed |= ImGui.Checkbox("半精度 EXR（体积约为 32 位的 1/3，相乘层误差约 1/4000）", ref half);
            ImGui.Unindent();
        }
        bool preview = shortcutSettings.ExportPreview;
        if (ImGui.Checkbox("生成预览图（最亮一帧的透明 PNG，多用几秒到十几秒）", ref preview))
        {
            shortcutSettings.ExportPreview = preview;
            changed = true;
        }
        bool sound = shortcutSettings.ExportSound;
        if (ImGui.Checkbox("附带音效（从游戏文件里读出这个特效的声音，存成 WAV）", ref sound))
        {
            shortcutSettings.ExportSound = sound;
            changed = true;
        }
        changed |= ImGui.Checkbox("另存遮挡预览 PNG（coverage，仅查看用）", ref coverage);
        if (h264 || prores) DrawFfmpegSetting();
        int raw = Math.Clamp(shortcutSettings.RawAfterExport, 0, 2);
        ImGui.TextUnformatted("导出成功后，原始数据：");
        changed |= ImGui.RadioButton("无损压缩并保留（可重新导出其他格式）", ref raw, (int)GenericSequence.AfterExport.Pack);
        changed |= ImGui.RadioButton("保持不压缩", ref raw, (int)GenericSequence.AfterExport.Keep);
        changed |= ImGui.RadioButton("删除（之后无法重新导出）", ref raw, (int)GenericSequence.AfterExport.Delete);
        if (raw == (int)GenericSequence.AfterExport.Delete && !exr && !prores)
            WrappedPresetText("注意：删除原始数据后，H.264 视频将是这次录制的唯一存档，以后无法再导出 EXR 或 ProRes。");
        if (changed)
        {
            shortcutSettings.ExportH264 = h264;
            shortcutSettings.ExportProRes = prores;
            shortcutSettings.ExportExr = exr;
            shortcutSettings.ExrHalf = half;
            shortcutSettings.ExportCoverage = coverage;
            shortcutSettings.RawAfterExport = raw;
            pi.SavePluginConfig(shortcutSettings);
        }
    }

    private void DrawFfmpegSetting()
    {
        string path = shortcutSettings.FfmpegPath ?? "";
        ImGui.SetNextItemWidth(320);
        if (ImGui.InputText("ffmpeg 位置（留空自动查找）###ffmpegPath", ref path, 512))
        {
            shortcutSettings.FfmpegPath = path;
            pi.SavePluginConfig(shortcutSettings);
            (ffmpegNotice, ffmpegFound) = ("", null);
        }
        ImGui.SameLine();
        ImGui.BeginDisabled(ffmpegCheck is { IsCompleted: false });
        if (ImGui.SmallButton("检测"))
        {
            ffmpegNotice = "正在检测……";
            AskForFfmpeg();
        }
        ImGui.EndDisabled();
        if (ffmpegNotice.Length > 0) WrappedPresetText(ffmpegNotice);
        else WrappedPresetText("找不到 ffmpeg 时会跳过视频，改为导出 EXR。");
    }

    private bool ffmpegAsked;
    private bool? ffmpegFound;

    private void AskForFfmpeg()
    {
        ffmpegAsked = true;
        var assembly = pi.AssemblyLocation;
        string? chosen = shortcutSettings.FfmpegPath;
        ffmpegCheck = Task.Run(() => GenericSequence.FindFfmpegAsync(assembly, chosen, lifetime.Token));
    }

    private void PollFfmpeg()
    {
        if (ffmpegCheck is { IsCompleted: true } done)
        {
            try
            {
                var info = done.GetAwaiter().GetResult();
                ffmpegFound = info.Path != null;
                ffmpegNotice = info.Path is { } found ? $"将使用：{found}（{info.Version}）" : info.Error ?? "没有找到 ffmpeg。";
            }
            catch (Exception e) { (ffmpegNotice, ffmpegFound) = (ShortBurstFailure(e), null); }
            ffmpegCheck = null;
        }
    }

    private Task<GenericSequence.ExportEntry[]>? reexportScan;
    private GenericSequence.ExportEntry[] reexportEntries = [];
    private Task<string>? reexportTask;
    private GenericSequence.ExportEntry? reexportRunning;
    private string? reexportConfirm;
    private string reexportNotice = "";
    private GenericSequence.Progress? reexportProgress;
    private long reexportReadTicks;
    private Task<GenericSequence.ExportEntry>? verifyTask;
    private string? verifyFolder;

    private void ScanExports()
    {
        // Without the capture add-on there is no capture folder. An exception here would
        // end this plugin's drawing until it is reloaded (S9).
        if (CaptureFolder(out string folder, out string problem))
        {
            var assembly = pi.AssemblyLocation;
            reexportScan = Task.Run(() => GenericSequence.ScanExportsAsync(assembly, folder, lifetime.Token));
        }
        else reexportNotice = problem;
    }

    private bool LatestOutputShown => genericOutput is { } output && pickedPreset?.Path is { } path && verificationTarget is { Last: { } last } target &&
        target.Path == path && last.RunId == output.RunId && verificationRun == null && genericTrial == null;

    private void StartReexport(GenericSequence.ExportEntry entry, string[] formats, bool overwrite)
    {
        var assembly = pi.AssemblyLocation;
        bool half = shortcutSettings.ExrHalf;
        string? ffmpeg = shortcutSettings.FfmpegPath;
        reexportConfirm = null;
        reexportNotice = "";
        reexportRunning = entry;
        reexportProgress = null;
        reexportTask = Task.Run(() => GenericSequence.ReexportAsync(assembly, entry, formats, half, ffmpeg, overwrite, lifetime.Token));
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
        // The GPU fell behind the redraws: the extension stops instead of saving a take with holes (M2g).
        if (message.Contains("operation_staging_queue_exhausted", StringComparison.Ordinal))
            return "显卡来不及处理，录制中途停下了，这次没有录成。请少勾几组绘制，或把画面拉远、让特效在画面里小一点，再录一次。";
        return message.Contains("operation_insufficient_memory_reserve", StringComparison.Ordinal)
            ? "可用内存不足，采集扩展没有开始录制。请关闭 After Effects 等占用大量内存的程序后再录。"
            : message;
    }

    private static bool CaptureFolder(out string folder, out string problem)
    {
        try { (folder, problem) = (FanSequenceBridge.CurrentSession().Directory, ""); return true; }
        catch (Exception e) { (folder, problem) = ("", ShortBurstFailure(e)); return false; }
    }

    private Task<string>? compactTask;
    private CancellationTokenSource? compactStop;
    // Folder work that must not overlap a recording or another export (S8, astra I05).
    private bool FolderWorkBusy => soundTask is { IsCompleted: false } || reexportTask is { IsCompleted: false } || verifyTask is { IsCompleted: false } ||
        compactTask is { IsCompleted: false };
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
                WrappedPresetText("正在无损压缩旧录制的原始数据，压缩完才能录制。可以随时停止或关闭游戏，下次会从中断处继续，不会丢失数据。");
                ImGui.BeginDisabled(compactStop is not { IsCancellationRequested: false });
                if (ImGui.SmallButton(compactStop is { IsCancellationRequested: true } ? "正在停止……###compactStop" : "停止压缩###compactStop")) compactStop?.Cancel();
                ImGui.EndDisabled();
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
                if (CaptureFolder(out string folder, out compactNotice))
                {
                    compactFolder = folder;
                    var assembly = pi.AssemblyLocation;
                    var stop = compactStop = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
                    compactTask = Task.Run(() => GenericSequence.CompactFolderAsync(assembly, folder, stop.Token));
                }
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
                bool stopped = compactStop is { IsCancellationRequested: true };
                compactNotice = lifetime.IsCancellationRequested ? "" : stopped ? "已停止。压缩好的保留，其余保持原样，下次会接着压缩。" : ShortBurstFailure(e);
                if (!stopped) log.Warning(e, "Raw compaction failed");
            }
            compactStop?.Dispose();
            compactStop = null;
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
            catch (GenericSequence.NotShownException e)
            {
                genericNotShown = true;
                genericNotice = e.Message;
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
            // The request is checked again where it is carried out: the preset, plan
            // or panel state may have changed since the key press (S8, astra I04).
            if (GenericStartProblem(BatchActive) is { } problem) throw new InvalidOperationException(problem);
            var target = verificationTarget ?? throw new InvalidOperationException("请先完成一次验证。");
            var receipt = target.Last ?? throw new InvalidOperationException("请先完成一次验证。");
            if (genericPlan is not { } plan || plan.RunId != receipt.RunId)
                throw new InvalidOperationException("验证结果已变化，请重新打开预设。");
            if (FanSequenceBridge.CurrentSession() != target.Session)
                throw new InvalidOperationException("当前游戏进程或采集目录已改变，请在本次游戏启动后重新验证。");
            string[] keys = plan.Plan.Keys.Where(k => genericChecked.Contains(k.Key)).Select(k => k.Key)
                .Take(GenericSequence.MaxKeys).ToArray();
            if (keys.Length == 0) throw new InvalidOperationException("请至少勾选一个候选标识。");
            int frames = Math.Clamp((int)MathF.Round(genericSeconds * 60), 2, GenericSequence.MaxFrames);
            var next = new GenericTrial(receipt.RunId, target.Session, keys, frames, lifetime.Token);
            var preset = pickedPreset!;   // checked by GenericStartProblem: the plan belongs to it
            var assembly = pi.AssemblyLocation;
            var options = GenericExportOptions();
            bool withSound = shortcutSettings.ExportSound;
            // S10: decided now; played on the framework thread once the add-on has the request.
            PlayRequest? play = (shortcutSettings.PlayOnRecord || BatchActive) && CanPlay ? new(PlayAction.Once, preset.Path, SpawnFor(preset), ScaleFor(preset), preset.Parts) : null;
            next.EffectPath = preset.Path;
            next.NeedsTarget = SpawnFor(preset) is PresetSpawn.Target or PresetSpawn.Link;
            next.Shot = BeginShot(preset, target.AssetSha256, target.GameBuild);
            next.Work = Task.Run(async () =>
            {
                var label = RecordingLabel.Create(next.Session.Directory, preset, target.GameBuild, DateTimeOffset.Now);
                var take = await GenericSequence.RecordAsync(next.Session, next.Keys, next.Frames, next.Stop.Token,
                    () => next.SaveRequested, () => { next.Clock.Start(); next.Recording = true; if (play != null) autoPlay = new(play, next); }, label).ConfigureAwait(false);
                GenericSequence.RequireShown(take);
                next.ProgressFile = GenericSequence.ProgressPath(take);
                next.Exporting = true;
                try { next.Shot?.Write(take.Index, take.Request.Token); }
                catch (Exception error) { log.Warning(error, "Could not save how the take was shot"); }
                var result = await GenericSequence.ExportAsync(assembly, take, options, next.Stop.Token).ConfigureAwait(false);
                string? sound = withSound ? AddSounds(result.Folder, preset, next.Stop.Token) : null;
                // What this export actually left, not what the setting says now (S8, astra I05).
                bool rawKept = File.Exists(take.Index) && !File.Exists(take.Index + ".raw-deleted.json");
                return new GenericOutput(next.RunId, take.Index, result.Folder, take.Frames, take.AffineMismatchFrames,
                    result.ImageBytes, result.Seconds, result.RawNote, result.Formats, result.VideoNote, rawKept, result.Preview, result.PreviewNote, result.Shot, sound);
            });
            genericNotice = "";
            genericNotShown = false;
            Interlocked.Exchange(ref genericCancel, 0);   // meant for an earlier take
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
