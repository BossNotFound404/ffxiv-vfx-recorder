using System.Numerics;
using Dalamud.Bindings.ImGui;
using RoundTableStudio;

namespace VfxRecorder;

// 0.9: turn a take of a lasting effect into a video that can go on for ever. Opened below a take in the
// library; needs its raw data. The take is not changed: a loop is a folder of its own inside it.
public sealed partial class Plugin
{
    private string? loopFolder;             // the export folder the panel is open for
    private string loopIndex = "", loopWork = "", loopNotice = "";
    private Task<GenericSequence.LoopAnswer>? loopFinding;
    private Task<(GenericSequence.LoopResult Made, string? Sound)>? loopMaking;
    private GenericSequence.LoopAnswer? loopFound;
    private GenericSequence.Progress? loopProgress;
    private int loopPick;
    private long loopSince, loopReadTicks;
    private string? loopMade;
    private bool LoopBusy => loopFinding is { IsCompleted: false } || loopMaking is { IsCompleted: false };

    private void ToggleLoop(string index, string folder)
    {
        bool close = loopFolder == folder;
        CloseLoop();
        if (close) return;
        loopFolder = folder;
        loopIndex = index;
        string work = loopWork = NewLoopWork();
        var assembly = pi.AssemblyLocation;
        var cancel = lifetime.Token;
        loopFinding = Task.Run(() => GenericSequence.FindLoopsAsync(assembly, index, folder, work, cancel), cancel);
    }

    // Never while it works: the buttons are off then.
    private void CloseLoop()
    {
        if (loopWork.Length > 0) RemoveLoopWork(loopWork);
        loopFolder = loopMade = null;
        loopIndex = loopWork = loopNotice = "";
        loopFinding = null;
        loopMaking = null;
        loopFound = null;
        loopProgress = null;
        loopPick = 0;
    }

    // The small pictures are kept no longer than the panel; a game that was closed meanwhile leaves them behind.
    private static string NewLoopWork()
    {
        string root = Path.Combine(Path.GetTempPath(), "VfxRecorder-loop");
        try
        {
            if (Directory.Exists(root))
                foreach (string old in Directory.GetDirectories(root))
                    if (Directory.GetLastWriteTimeUtc(old) < DateTime.UtcNow.AddDays(-1)) RemoveLoopWork(old);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        return Path.Combine(root, Guid.NewGuid().ToString("N"));
    }

    private static void RemoveLoopWork(string work)
    {
        try { if (Directory.Exists(work)) Directory.Delete(work, true); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    private void PollLoop()
    {
        if (LoopBusy)
        {
            if (Environment.TickCount64 - loopReadTicks <= 250) return;
            loopReadTicks = Environment.TickCount64;
            loopProgress = GenericSequence.ReadLoopProgress(loopWork) ?? loopProgress;
            return;
        }
        if (loopFinding is { } finding)
        {
            loopFinding = null;
            loopProgress = null;
            loopSince = Environment.TickCount64;
            try
            {
                loopFound = finding.GetAwaiter().GetResult();
                if (loopFound.Loops.Length == 0) loopNotice = loopFound.Nothing;
            }
            catch (Exception e) { LoopFailed(e); }
        }
        if (loopMaking is { } making)
        {
            loopMaking = null;
            loopProgress = null;
            try
            {
                var (made, sound) = making.GetAwaiter().GetResult();
                loopMade = made.Folder;
                loopNotice = made.Summary + sound;
            }
            catch (Exception e) { LoopFailed(e); }
        }
    }

    private void LoopFailed(Exception e)
    {
        loopNotice = lifetime.IsCancellationRequested ? "" : ShortBurstFailure(e);
        if (!lifetime.IsCancellationRequested) log.Warning(e, "No loop was made");
    }

    private void StartLoop(GenericSequence.LoopPoint loop, string[] formats)
    {
        var assembly = pi.AssemblyLocation;
        var parts = PartsOfSets();
        string index = loopIndex, folder = loopFolder!, work = loopWork;
        string? ffmpeg = shortcutSettings.FfmpegPath;
        var cancel = lifetime.Token;
        loopNotice = "";
        loopMade = null;
        loopMaking = Task.Run(async () =>
        {
            var made = await GenericSequence.MakeLoopAsync(assembly, index, folder, loop, formats, ffmpeg, work, cancel).ConfigureAwait(false);
            try
            {
                if (!SoundExport.HasPlaceSounds(folder)) return (made, null);
                using var source = new GameSounds(SqpackFolder);
                return (made, SoundExport.ForLoop(folder, made.Folder, made.CompSeconds, path => parts.GetValueOrDefault(path), source, cancel));
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                // The loop itself is complete; its script falls back to the sounds of the take.
                log.Warning(e, "The sounds of a loop were not made");
                return (made, "音效没能跟着循环，只在开头放一遍：" + ShortBurstFailure(e));
            }
        }, cancel);
    }

    private void DrawLoop(string folder)
    {
        if (loopFolder != folder) return;
        PollLoop();
        ImGui.Indent();
        if (LoopBusy)
        {
            var p = loopProgress;
            bool finding = loopFinding != null;
            ImGui.ProgressBar(p is { Total: > 0 } ? Math.Clamp(p.Done / (float)p.Total, 0, 1) : 0, new(-1, 0), p is { Total: > 0 } ? $"{p.Done}/{p.Total}" : "");
            WrappedPresetText(finding ? "正在找能循环的位置……" : p is { Total: > 0 } && p.Done >= p.Total ? "正在收尾……" : "正在做循环……");
        }
        else if (loopFound is { Loops.Length: > 0 } found)
        {
            loopPick = Math.Clamp(loopPick, 0, found.Loops.Length - 1);
            ImGui.BeginGroup();
            ImGui.TextUnformatted("能循环的位置：");
            for (int i = 0; i < found.Loops.Length; i++)
                if (ImGui.RadioButton(found.Loops[i].Text + "###loop" + i, loopPick == i) && loopPick != i)
                {
                    loopPick = i;
                    loopSince = Environment.TickCount64;
                }
            string[] formats = GenericSequence.LoopFormats(ChosenFormats());
            ImGui.BeginDisabled(IsBusy());
            if (ImGui.Button($"做成循环（{string.Join("、", formats.Select(GenericSequence.FormatName))}）###loopMake")) StartLoop(found.Loops[loopPick], formats);
            ImGui.EndDisabled();
            if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
                ImGui.SetTooltip("在素材文件夹里新建一个「05-循环」文件夹，原来的素材不变。格式在「设置」里选，循环只有视频格式。");
            ImGui.EndGroup();
            ImGui.SameLine();
            DrawLoopPreview(found, found.Loops[loopPick]);
            WrappedPresetText("预览和成品的接头处都有一小段淡化。火花、烟雾这类随机的画面，在那里可能有短暂的重影。");
        }
        if (loopNotice.Length > 0) WrappedPresetText(loopNotice);
        if (loopMade is { } made && ImGui.SmallButton("打开循环文件夹###loopOpen")) OpenDirectory(made);
        ImGui.Unindent();
    }

    private void DrawLoopPreview(GenericSequence.LoopAnswer found, GenericSequence.LoopPoint loop)
    {
        float scale = Math.Min(Math.Clamp(ImGui.GetContentRegionAvail().X, 96f, 300f) / found.Width, 300f / found.Height);
        var size = new Vector2(found.Width, found.Height) * scale;
        // All of them every time: one that is not asked for is unloaded and would be missing when it comes round again.
        var pictures = new Dictionary<int, ImTextureID>();
        Exception? problem = null;
        int[] sheets = found.SheetsOf(loop);
        foreach (int sheet in sheets)
            if (reviewTextures.GetFromFile(found.Sheets[sheet]).TryGetWrap(out var texture, out var error)) pictures[sheet] = texture.Handle;
            else (problem, loopSince) = (problem ?? error, Environment.TickCount64);
        int cells = found.Columns * found.Rows;
        var (frame, into, share) = found.At(loop, (Environment.TickCount64 - loopSince) / 1000d);
        if (pictures.Count < sheets.Length)
        {
            var at = ImGui.GetCursorScreenPos();
            ImGui.Dummy(size);
            ImGui.GetWindowDrawList().AddText(at, ImGui.GetColorU32(ImGuiCol.TextDisabled), problem == null ? "正在加载预览……" : "预览显示不出来，不影响做循环");
            return;
        }
        (Vector2 From, Vector2 To) Cell(int at)
        {
            var one = new Vector2(1f / found.Columns, 1f / found.Rows);
            var from = new Vector2(at % cells % found.Columns, at % cells / found.Columns) * one;
            return (from, from + one);
        }
        var cell = Cell(frame);
        ImGui.Image(pictures[frame / cells], size, cell.From, cell.To);
        if (into < 0) return;
        cell = Cell(into);
        ImGui.GetWindowDrawList().AddImage(pictures[into / cells], ImGui.GetItemRectMin(), ImGui.GetItemRectMax(), cell.From, cell.To, ImGui.GetColorU32(new Vector4(1, 1, 1, share)));
    }
}
