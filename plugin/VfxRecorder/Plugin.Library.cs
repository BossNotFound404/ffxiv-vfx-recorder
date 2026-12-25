using System.Numerics;
using Dalamud.Bindings.ImGui;

namespace VfxRecorder;

// S10: every generic recording that was exported, by library group, with its preview picture.
// Replaces the list under 「更多操作 › 重新导出旧录制」; the actions are the same.
public sealed partial class Plugin
{
    private string librarySearch = "";
    private string? libraryGroup;            // null: every group
    private int librarySort;                 // 0 newest first, 1 by name
    private bool libraryListed, selectLibraryTab;
    private const string OutsideGroup = "\u0001outside", LooseGroup = "\u0001loose";
    private static readonly Vector2 Thumbnail = new(96, 72);

    private static string GroupKey(GenericSequence.ExportEntry e) => e.Group switch { null => OutsideGroup, "" => LooseGroup, var g => g };

    private static string GroupLabel(string key) => key switch
    {
        OutsideGroup => "素材库外的旧录制", LooseGroup => "素材库（未分组）", _ => key,
    };

    // From step 5 of a fresh take.
    private void ShowInLibrary(string folder)
    {
        librarySearch = Path.GetFileName(folder);
        libraryGroup = null;
        selectLibraryTab = true;
        if (reexportScan == null) ScanExports();
    }

    private void DrawLibrary()
    {
        if (!libraryListed)
        {
            libraryListed = true;
            if (reexportEntries.Length == 0 && reexportScan == null) ScanExports();
        }
        if (reexportTask is { } task)
        {
            if (!task.IsCompleted)
            {
                if (reexportRunning is { } running && Environment.TickCount64 - reexportReadTicks > 250)
                {
                    reexportReadTicks = Environment.TickCount64;
                    reexportProgress = GenericSequence.ReadProgress(GenericSequence.ReexportProgressPath(running)) ?? reexportProgress;
                }
                var p = reexportProgress;
                ImGui.ProgressBar(p is { Total: > 0 } ? Math.Clamp(p.Done / (float)p.Total, 0, 1) : 0, new Vector2(-1, 0),
                    p is { Total: > 0 } ? $"{p.Done}/{p.Total}" : "");
                WrappedPresetText($"正在补导出 {reexportRunning?.Name}……");
                return;
            }
            try
            {
                reexportNotice = task.GetAwaiter().GetResult();
                ScanExports(); // shows the new formats
            }
            catch (GenericSequence.FormatsExistException e) { reexportNotice = e.Message; reexportConfirm = reexportRunning is { } asked ? (asked.Folder, reexportFormats) : null; }
            catch (Exception e) { reexportNotice = lifetime.IsCancellationRequested ? "" : "补导出未完成。" + ShortBurstFailure(e); }
            reexportTask = null;
            reexportProgress = null;
        }
        if (reexportScan is { IsCompleted: true } scan)
        {
            reexportScan = null;
            try { reexportEntries = scan.GetAwaiter().GetResult(); if (reexportEntries.Length == 0 && reexportNotice.Length == 0) reexportNotice = "采集目录里还没有通用录制的导出。"; }
            catch (Exception e) { reexportNotice = lifetime.IsCancellationRequested ? "" : ShortBurstFailure(e); }
        }
        if (verifyTask is { IsCompleted: true } verified)
        {
            try
            {
                var updated = verified.GetAwaiter().GetResult();
                reexportEntries = reexportEntries.Select(e => e.Folder == updated.Folder
                    ? updated with { Group = e.Group, Preview = e.Preview, Seconds = e.Seconds, PresetName = e.PresetName, Shot = e.Shot, Modified = e.Modified }
                    : e).ToArray();
                reexportNotice = $"{updated.Name}：核验完成。" + updated.VerifiedText;
            }
            catch (Exception e) { reexportNotice = lifetime.IsCancellationRequested ? "" : "核验未完成。" + ShortBurstFailure(e); }
            verifyTask = null;
            verifyFolder = null;
        }

        string[] formats = ChosenFormats();
        bool busy = IsBusy() || genericTrial != null || compactTask != null || StillBusy || LoopBusy;
        PollSounds();
        ImGui.SetNextItemWidth(180);
        ImGui.InputTextWithHint("###librarySearch", "按名字搜索", ref librarySearch, 80);
        ImGui.SameLine();
        ImGui.SetNextItemWidth(150);
        var keys = reexportEntries.Select(GroupKey).Distinct().OrderBy(k => k.StartsWith('\u0001')).ThenBy(k => k, StringComparer.CurrentCulture).ToList();
        if (ImGui.BeginCombo("###libraryGroup", libraryGroup == null ? "全部分组" : GroupLabel(libraryGroup)))
        {
            if (ImGui.Selectable("全部分组", libraryGroup == null)) libraryGroup = null;
            foreach (var key in keys)
                if (ImGui.Selectable(GroupLabel(key) + "###g" + key, libraryGroup == key)) libraryGroup = key;
            ImGui.EndCombo();
        }
        ImGui.SameLine();
        ImGui.SetNextItemWidth(110);
        ImGui.Combo("###librarySort", ref librarySort, "最新在前\0按名字\0");
        ImGui.SameLine();
        ImGui.BeginDisabled(busy || reexportScan != null);
        if (ImGui.SmallButton(reexportScan != null ? "正在读取……" : "刷新"))
        {
            reexportNotice = "";
            reexportConfirm = null;
            ScanExports();
        }
        ImGui.EndDisabled();

        var shown = reexportEntries.Where(e => librarySearch.Length == 0 ||
                e.Name.Contains(librarySearch, StringComparison.CurrentCultureIgnoreCase) ||
                e.PresetName?.Contains(librarySearch, StringComparison.CurrentCultureIgnoreCase) == true)
            .Where(e => libraryGroup == null || GroupKey(e) == libraryGroup);
        shown = librarySort == 1 ? shown.OrderBy(e => e.Name, StringComparer.CurrentCulture) : shown.OrderByDescending(e => e.Modified);
        var list = shown.ToList();
        var pending = list.Where(e => e.Interrupted != null || !e.ManifestReadable).ToList();
        ImGui.TextDisabled($"共 {reexportEntries.Length} 条" + (list.Count != reexportEntries.Length ? $" · 显示 {list.Count} 条" : "") +
            (pending.Count > 0 ? $" · 待处理 {pending.Count} 条" : "") +
            $" · 补导出格式：{string.Join("、", formats.Select(GenericSequence.FormatName))}（在「设置」里选）");
        if (libraryAway) ImGui.TextColored(Attention, $"素材库位置现在打不开：{shortcutSettings.LibraryFolder}。那里的素材没有列出来。");
        if (reexportNotice.Length > 0) WrappedPresetText(reexportNotice);
        DrawSoundBatch(list, busy);
        DrawSpace();
        DrawRemovalBar(list, busy);
        ImGui.Separator();
        if (removal == Removal.None) { DrawLibraryList(list, pending, formats, busy); return; }
        // Scrolled by itself, so that what is chosen stays in sight.
        if (ImGui.BeginChild("###removalList", new Vector2(0, Math.Max(ImGui.GetContentRegionAvail().Y, 200))))
        {
            if (removal == Removal.Repeats) DrawRepeats(formats, busy);
            else DrawLibraryList(list, pending, formats, busy);
        }
        ImGui.EndChild();
    }

    private void DrawLibraryList(List<GenericSequence.ExportEntry> list, List<GenericSequence.ExportEntry> pending, string[] formats, bool busy)
    {
        if (pending.Count > 0)
        {
            ImGui.TextColored(Attention, "需要处理");
            foreach (var entry in pending) DrawLibraryRow(entry, formats, busy);
            ImGui.Separator();
        }
        foreach (var group in list.Except(pending).GroupBy(GroupKey)
                     .OrderBy(g => g.Key.StartsWith('\u0001')).ThenBy(g => g.Key == OutsideGroup).ThenBy(g => g.Key, StringComparer.CurrentCulture))
        {
            ImGui.SetNextItemOpen(group.Key != OutsideGroup || librarySearch.Length > 0, ImGuiCond.Appearing);
            if (!ImGui.CollapsingHeader($"{GroupLabel(group.Key)}（{group.Count()}）###lib{group.Key}")) continue;
            foreach (var entry in group) DrawLibraryRow(entry, formats, busy);
        }
    }

    private void DrawLibraryRow(GenericSequence.ExportEntry entry, string[] formats, bool busy)
    {
        ImGui.PushID(entry.Folder);
        DrawRemovalTick(entry, busy);
        DrawThumbnail(entry.Preview);
        ImGui.SameLine();
        ImGui.BeginGroup();
        ImGui.TextUnformatted(entry.Name);
        string length = entry.Seconds is { } s ? FormattableString.Invariant($"{s:0.0} 秒 · ") : "";
        string when = entry.Modified > 0 ? " · " + DateTimeOffset.FromUnixTimeSeconds(entry.Modified).ToLocalTime().ToString("MM-dd HH:mm") : "";
        WrappedPresetText(entry.ManifestText is { } manifest
            ? $"{manifest} · {entry.FramesText} · 等待恢复"
            : $"{length}{entry.FramesText} · {entry.HaveText}{(soundCounts.TryGetValue(entry.Folder, out int sounds) ? $" · {sounds} 个音效" : "")} · {entry.RawText}{when}");
        if (entry.Shot is { } shot) WrappedPresetText(shot);
        if (entry.DamagedText is { } damaged) WrappedPresetText(damaged);
        if (entry.PendingText is { } text) WrappedPresetText(text + "（备份目录中的 journal.json 记录了每一步。）");
        bool idle = !busy && verifyTask == null;
        if (ImGui.SmallButton("打开素材")) OpenDirectory(entry.ManifestText == "导出目录不存在" ? Path.GetDirectoryName(entry.Folder)! : entry.Folder);
        if (entry.ManifestReadable)
        {
            ImGui.SameLine();
            var again = PresetOf(entry);
            ImGui.BeginDisabled(!idle || again == null);
            if (ImGui.SmallButton("重录") && again != null && presetLibrary is { } library)
            {
                effectSearch = "";
                effectEverywhere = effectFresh = false;
                PickPreset(library, again.Group, again);
                selectRecordTab = true;
            }
            ImGui.EndDisabled();
            if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
                ImGui.SetTooltip(again == null ? "预设库里没有同名的特效。" : "到「录制」页选中这个特效。原来的素材保留。");
            ImGui.SameLine();
            if (ImGui.SmallButton(verifyFolder == entry.Folder ? "核验中……###rowMore" : "更多…###rowMore")) ImGui.OpenPopup("###rowMenu");
            DrawLibraryMenu(entry, formats, idle);
            if (removal == Removal.None && removalAsked && removalTicks.Contains(entry.Folder)) DrawRemovalQuestion(busy);
            if (stillFolder == entry.Folder) { ImGui.SameLine(); DrawStillButton(entry.Index, entry.Folder, entry.Folder); }
            if (loopFolder == entry.Folder)
            {
                ImGui.SameLine();
                ImGui.BeginDisabled(LoopBusy);
                if (ImGui.SmallButton("收起循环###loopClose")) CloseLoop();
                ImGui.EndDisabled();
            }
            if (entry.CanExport && reexportConfirm is { } confirm && confirm.Folder == entry.Folder)
            {
                ImGui.BeginDisabled(!idle);
                if (ImGui.SmallButton($"确认覆盖并导出 {string.Join("、", confirm.Formats.Select(GenericSequence.FormatName))}")) StartReexport(entry, confirm.Formats, overwrite: true);
                ImGui.EndDisabled();
                ImGui.SameLine();
                if (ImGui.SmallButton("取消")) { reexportConfirm = null; reexportNotice = ""; }
            }
        }
        ImGui.EndGroup();
        DrawStill(entry.Folder);
        DrawLoop(entry.Folder);
        ImGui.Separator();
        ImGui.PopID();
    }

    private void DrawLibraryMenu(GenericSequence.ExportEntry entry, string[] formats, bool idle)
    {
        if (!ImGui.BeginPopup("###rowMenu")) return;
        if (ImGui.MenuItem("核验文件是否完整", "", false, idle))
        {
            var assembly = pi.AssemblyLocation;
            string? ffmpeg = shortcutSettings.FfmpegPath;
            verifyFolder = entry.Folder;
            reexportNotice = "";
            verifyTask = Task.Run(() => GenericSequence.VerifyExportAsync(assembly, entry, ffmpeg, lifetime.Token));
        }
        if (entry.CanExport)
        {
            if (ImGui.MenuItem($"补导出 {string.Join("、", formats.Select(GenericSequence.FormatName))}", "", false, idle)) StartReexport(entry, formats, overwrite: false);
            if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled)) ImGui.SetTooltip("用原始数据再导出，格式在「设置」里选。已有的文件会先问你。");
            if (stillFolder != entry.Folder && ImGui.MenuItem("导出静态图…", "", false, idle)) ToggleStill(entry.Index, entry.Folder);
            if (loopFolder != entry.Folder && ImGui.MenuItem("做成循环…", "", false, idle)) ToggleLoop(entry.Index, entry.Folder);
            if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled)) ImGui.SetTooltip("一直播放的特效（地面范围、塔、场地机关等）可以做成循环，在 AE 里拖多长都行。");
        }
        if (entry.Interrupted == null && ImGui.MenuItem(soundCounts.ContainsKey(entry.Folder) ? "重做音效" : "补音效", "", false, idle)) StartSounds([entry]);
        if (ImGui.MenuItem("复制名字")) ImGui.SetClipboardText(entry.Name);
        if (removal == Removal.None && ImGui.MenuItem("删除这次录制…", "", false, idle && entry.Removable)) { removalTicks.Clear(); removalTicks.Add(entry.Folder); removalAsked = true; }
        ImGui.EndPopup();
    }

    // The effect a take was made of, by name; the one in the same group first.
    private EffectPreset? PresetOf(GenericSequence.ExportEntry entry) => entry.PresetName is { Length: > 0 } name && presetLibrary is { } library
        ? library.Presets.Where(p => p.Name == name).OrderByDescending(p => RecordingLabel.Clean(p.Group, RecordingLabel.MaxGroup, PresetLibrary.DefaultGroup) == entry.Group).FirstOrDefault()
        : null;

    private void DrawThumbnail(string? picture)
    {
        // Only a row on screen loads its picture.
        if (picture != null && ImGui.IsRectVisible(Thumbnail) &&
            reviewTextures.GetFromFile(picture).TryGetWrap(out var texture, out _))
        {
            float scale = Math.Min(Thumbnail.X / texture.Width, Thumbnail.Y / texture.Height);
            var size = new Vector2(texture.Width * scale, texture.Height * scale);
            var start = ImGui.GetCursorPos();
            ImGui.SetCursorPos(start + (Thumbnail - size) / 2);
            ImGui.Image(texture.Handle, size);
            ImGui.SetCursorPos(start);
            ImGui.Dummy(Thumbnail);   // the row lays out around the whole box
            return;
        }
        var min = ImGui.GetCursorScreenPos();
        ImGui.Dummy(Thumbnail);
        var draw = ImGui.GetWindowDrawList();
        draw.AddRect(min, min + Thumbnail, ImGui.GetColorU32(ImGuiCol.Border));
        string text = picture == null ? "无预览" : "";
        var size2 = ImGui.CalcTextSize(text);
        draw.AddText(min + (Thumbnail - size2) / 2, ImGui.GetColorU32(ImGuiCol.TextDisabled), text);
    }
}
