using Dalamud.Bindings.ImGui;

namespace VfxRecorder;

// 0.8.0: where the library is, and deleting takes from it: one, several, or older ones of the same effect.
// A deleted take is gone whole, raw data included, as if it had never been recorded; it goes to the recycle bin.
public sealed partial class Plugin
{
    private enum Removal { None, Pick, Repeats }

    private Removal removal;
    private bool removalAsked, libraryAway;
    private readonly HashSet<string> removalTicks = new(StringComparer.OrdinalIgnoreCase);   // export folders
    private string placeNotice = "";

    private void EndRemoval()
    {
        removal = Removal.None;
        removalAsked = false;
        removalTicks.Clear();
    }

    private void DrawRemovalBar(List<GenericSequence.ExportEntry> listed, bool busy)
    {
        ImGui.BeginDisabled(busy || FolderWorkBusy || reexportScan != null);
        if (removal == Removal.None)
        {
            if (ImGui.SmallButton("选几个删除…")) { EndRemoval(); removal = Removal.Pick; }
            ImGui.SameLine();
            if (ImGui.SmallButton("清理重复录制…"))
            {
                EndRemoval();
                removal = Removal.Repeats;
                foreach (var same in GenericSequence.Repeats(reexportEntries)) removalTicks.UnionWith(same.Skip(1).Select(e => e.Folder));
            }
            ImGui.EndDisabled();
            return;
        }
        if (removal == Removal.Pick)
        {
            if (ImGui.SmallButton("全选列出的")) { removalTicks.UnionWith(listed.Where(e => e.Removable).Select(e => e.Folder)); removalAsked = false; }
            ImGui.SameLine();
        }
        if (ImGui.SmallButton("都不选")) { removalTicks.Clear(); removalAsked = false; }
        ImGui.SameLine();
        if (ImGui.SmallButton("退出删除")) { EndRemoval(); ImGui.EndDisabled(); return; }
        ImGui.EndDisabled();

        var chosen = Ticked();
        int hidden = removal == Removal.Pick ? chosen.Except(listed).Count() : 0;
        ImGui.TextUnformatted($"已选 {chosen.Length} 条，{GenericSequence.Megabytes(chosen.Sum(e => e.Bytes))}" + (hidden > 0 ? $"（其中 {hidden} 条不在下面的列表里）" : ""));
        if (removalAsked) { DrawRemovalQuestion(busy); return; }
        ImGui.SameLine();
        ImGui.BeginDisabled(chosen.Length == 0 || busy);
        if (ImGui.SmallButton("删除选中的…")) removalAsked = true;
        ImGui.EndDisabled();
    }

    private GenericSequence.ExportEntry[] Ticked() => reexportEntries.Where(e => e.Removable && removalTicks.Contains(e.Folder)).ToArray();

    private void DrawRemovalTick(GenericSequence.ExportEntry entry, bool busy)
    {
        if (removal == Removal.None) return;
        bool ticked = removalTicks.Contains(entry.Folder);
        ImGui.BeginDisabled(busy || !entry.Removable);
        if (ImGui.Checkbox("###remove", ref ticked))
        {
            if (ticked) removalTicks.Add(entry.Folder); else removalTicks.Remove(entry.Folder);
            removalAsked = false;
        }
        ImGui.EndDisabled();
        if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled)) ImGui.SetTooltip(entry.Removable ? "勾上的会删除。" : "上次补导出没有完成，请先处理。");
        ImGui.SameLine();
    }

    private void DrawRemovalQuestion(bool busy)
    {
        var chosen = Ticked();
        if (chosen.Length == 0) { removalAsked = false; return; }
        string whole = "";
        if (removal == Removal.Repeats && GenericSequence.Repeats(reexportEntries).Count(same => same.All(e => removalTicks.Contains(e.Folder))) is > 0 and var none)
            whole = $"其中 {none} 个特效一条都不留。";
        ImGui.PushTextWrapPos(0);
        ImGui.TextColored(Attention, $"要删除{(chosen.Length == 1 ? "这次录制" : $"这 {chosen.Length} 次录制")}吗？成品、音效、静态图和原始数据会一起删掉，等于没有录过。" +
            $"共 {GenericSequence.Megabytes(chosen.Sum(e => e.Bytes))}，先移到回收站，清空之前还能还原。{whole}");
        ImGui.PopTextWrapPos();
        ImGui.BeginDisabled(busy || FolderWorkBusy || reexportScan != null);
        if (PanelLook.Delete("确认删除###removeYes")) StartRemoval(chosen);
        ImGui.EndDisabled();
        ImGui.SameLine();
        if (ImGui.Button("取消###removeNo"))
        {
            removalAsked = false;
            if (removal == Removal.None) removalTicks.Clear();
        }
    }

    private void DrawRepeats(string[] formats, bool busy)
    {
        var repeats = GenericSequence.Repeats(reexportEntries);
        if (repeats.Length == 0) { WrappedPresetText(reexportScan != null ? "正在读取……" : "没有重复的录制。"); return; }
        WrappedPresetText($"同一分组里录了不止一次的特效，共 {repeats.Length} 个。名字相近但特效文件不同的，不算重复。勾上的会删除，已默认只留最新的一条。最新的不一定最好，请先看预览图和拍摄信息，想留哪条就取消哪条的勾。");
        foreach (var same in repeats)
        {
            ImGui.SetNextItemOpen(true, ImGuiCond.Appearing);
            int kept = same.Count(e => !removalTicks.Contains(e.Folder));
            if (!ImGui.CollapsingHeader($"{same[0].PresetName ?? same[0].Name}（{GroupLabel(GroupKey(same[0]))}）· 共 {same.Length} 条，留 {kept} 条###same{same[0].Group}{same[0].Effect}")) continue;
            ImGui.TextDisabled("特效文件：" + Path.GetFileName(same[0].Effect));
            if (ImGui.IsItemHovered()) Hint(same[0].Effect!);
            foreach (var entry in same) DrawLibraryRow(entry, formats, busy);
        }
    }

    private void StartRemoval(GenericSequence.ExportEntry[] chosen)
    {
        string library = shortcutSettings.LibraryFolder;
        reexportNotice = "";
        StartFolderWork(false, (assembly, folder, stop) => GenericSequence.RemoveExportsAsync(assembly, folder, library, chosen, stop));
        if (compactTask == null) { (reexportNotice, compactNotice) = (compactNotice, ""); return; }
        compactRemoves = true;
        EndRemoval();
    }

    // The task has ended, whatever came of it.
    private void FinishRemoval()
    {
        compactRemoves = false;
        string notice = compactNotice;
        compactNotice = "";
        batchRecorded.Clear();   // what is gone counts as not recorded
        if (genericOutput is { } output && !Directory.Exists(output.Folder)) genericOutput = null;
        if (stillFolder != null && !Directory.Exists(stillFolder)) stillFolder = null;
        if (loopFolder != null && !Directory.Exists(loopFolder)) CloseLoop();
        reexportConfirm = null;
        if (lifetime.IsCancellationRequested) return;
        ScanExports();
        reexportNotice = notice;
    }

    private void DrawPlaces()
    {
        string chosen = shortcutSettings.LibraryFolder;
        string? now = chosen.Length > 0 ? chosen : captureFolder is { } captures ? RecordingLabel.LibraryFolder(captures, null) : null;
        WrappedPresetText("素材库（成品）：" + (now ?? "默认，在原始数据的文件夹里") + (chosen.Length > 0 ? "" : "（默认）"));
        bool busy = IsBusy() || FolderWorkBusy;
        ImGui.BeginDisabled(busy);
        if (ImGui.SmallButton("选文件夹…###libraryChoose"))
            savedDialogs.OpenFolderDialog("素材库放在哪里", (bool accepted, string folder) => { if (accepted) ChooseLibrary(folder); }, now != null && Directory.Exists(now) ? now : null);
        ImGui.EndDisabled();
        ImGui.SameLine();
        ImGui.BeginDisabled(now == null);
        if (ImGui.SmallButton("打开###libraryOpen") && now != null)
        {
            if (Directory.Exists(now)) { placeNotice = ""; OpenDirectory(now); }
            else placeNotice = "这个文件夹还没有建立，录完第一个素材就有了。";
        }
        ImGui.EndDisabled();
        if (chosen.Length > 0)
        {
            ImGui.SameLine();
            ImGui.BeginDisabled(busy);
            if (ImGui.SmallButton("恢复默认###libraryDefault")) ChooseLibrary("");
            ImGui.EndDisabled();
        }
        if (placeNotice.Length > 0) WrappedPresetText(placeNotice);
        WrappedPresetText("改了以后，新录的存到新位置。旧素材留在原处，默认位置里的仍会列出来。换电脑时把这个文件夹复制过去就能用。");
        ImGui.Spacing();
        WrappedPresetText("原始数据：" + (captureFolder ?? captureProblem ?? "正在读取……"));
        if (captureFolder is { } raw && ImGui.SmallButton("打开###rawOpen")) OpenDirectory(raw);
        WrappedPresetText("以后补导出其他格式要用。位置写在游戏文件夹的 GreenScreenDrawProbe.lab.ini 里，这里只显示。");
    }

    private void ChooseLibrary(string folder)
    {
        if (IsBusy() || FolderWorkBusy) { placeNotice = "正在录制或整理，完成后再改。"; return; }
        if (folder.Length > 0)
        {
            if (RecordingLabel.LibraryProblem(folder, captureFolder) is { } problem) { placeNotice = problem; return; }
            folder = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));
            try { RecordingLabel.RequireWritable(folder); }
            catch (InvalidDataException error) { placeNotice = error.Message; return; }
            if (captureFolder is { } captures && string.Equals(folder, RecordingLabel.LibraryFolder(captures, null), StringComparison.OrdinalIgnoreCase)) folder = "";
        }
        string before = shortcutSettings.LibraryFolder;
        shortcutSettings.LibraryFolder = folder;
        pi.SavePluginConfig(shortcutSettings);
        placeNotice = "已保存。" + (before.Length > 0 && before != folder ? $"{before} 里的素材还在，只是不再列出来。" : "");
        batchRecorded.Clear();
        EndRemoval();
        libraryListed = false;
        reexportEntries = [];
    }
}
