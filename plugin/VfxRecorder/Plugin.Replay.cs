using System.Numerics;
using Dalamud.Bindings.ImGui;
using Lumina.Excel.Sheets;
using ReplayList;

namespace VfxRecorder;

// R7: presets straight from a duty recording. All reading is done on another thread, from files, with a
// reader of the game's files of its own that is dropped afterwards.
public sealed partial class Plugin
{
    private Task<ReplayFileInfo[]>? replayListing;
    private Task<ReplayResult>? replayReading;
    private CancellationTokenSource? replayCancel;
    private (ReplayFileInfo Info, string Label)[] replayFiles = [];
    private ReplayFileInfo? replayChosen;
    private string replayChosenLabel = "";
    private ReplayResult? replayResult;
    private bool replayListed, replayFresh = true, selectBatchTab;
    private string replayNotice = "", replaySearch = "", replayGroup = "";
    private readonly HashSet<string> replayPicked = new(StringComparer.Ordinal), replayHidden = [];
    private IReadOnlyList<EffectPreset>? replayOwnedOf;
    private Dictionary<string, string> replayOwned = [];

    private static string GameFolder => Path.GetDirectoryName(Environment.ProcessPath)!;

    private void ListReplays()
    {
        replayListed = true;
        string game = GameFolder, documents = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
        replayListing = Task.Run(() => ReplayPick.Folder(game, documents) is { } folder ? ReplayPick.Recent(folder) : []);
    }

    private string ReplayLabel(ReplayFileInfo info)
    {
        string? duty = presetData.GetExcelSheet<ContentFinderCondition>().GetRowOrDefault(info.Duty)?.Name.ExtractText();
        return FormattableString.Invariant($"{(string.IsNullOrEmpty(duty) ? $"副本 {info.Duty}" : duty)}　{info.At:yyyy-MM-dd HH:mm}　{info.Bytes / 1048576.0:0.0} MB");
    }

    private void ChooseReplay(ReplayFileInfo info) => (replayChosen, replayChosenLabel) = (info, ReplayLabel(info));

    private void ReadReplay(ReplayFileInfo info)
    {
        StopReplayReading();
        (replayResult, replayNotice) = (null, "");
        replayPicked.Clear();
        var cancel = replayCancel = new();
        var token = cancel.Token;
        string sqpack = Path.Combine(GameFolder, "sqpack");
        replayReading = Task.Run(() =>
        {
            using var tables = new GameTables(sqpack);
            token.ThrowIfCancellationRequested();
            return ReplayPick.Read(ReplayPick.Load(info.File), tables, tables.DutyName, info.At, token);
        }, token);
    }

    // What is still running notices at its next step; its result is not looked at any more.
    private void StopReplayReading()
    {
        replayCancel?.Cancel();
        if (replayReading is { } old) _ = old.ContinueWith(t => _ = t.Exception, TaskScheduler.Default);
        (replayCancel, replayReading) = (null, null);
    }

    private void PollReplay()
    {
        if (replayListing is { IsCompleted: true } listing)
        {
            replayListing = null;
            if (listing.IsCompletedSuccessfully)
            {
                replayFiles = listing.Result.Select(i => (i, ReplayLabel(i))).ToArray();
                if (replayChosen == null && replayFiles.Length > 0) (replayChosen, replayChosenLabel) = replayFiles[0];
            }
            else replayNotice = ReplayFailure("无法列出录像。", listing.Exception!);
        }
        if (replayReading is { IsCompleted: true } reading)
        {
            replayReading = null;
            replayCancel = null;
            if (reading.IsCompletedSuccessfully)
            {
                replayResult = reading.Result;
                replayGroup = replayResult.Duty.Length <= PresetLibrary.MaxGroupLength ? replayResult.Duty : replayResult.Duty[..PresetLibrary.MaxGroupLength];
                replayHidden.Clear();
                replayHidden.Add(EffectList.Hit);
            }
            else if (!reading.IsCanceled) replayNotice = ReplayFailure("没有读完这个录像。", reading.Exception!);
        }
    }

    // A recording is other people's too: nothing of it goes to the log, only where it failed.
    private string ReplayFailure(string what, AggregateException error)
    {
        var cause = error.GetBaseException();
        log.Warning("Replay list failed: {Kind} {Trace}", cause.GetType().Name, cause.StackTrace ?? "");
        return what + (cause is InvalidDataException or IOException or UnauthorizedAccessException ? cause.Message : "录像内容和预期不一样，可能是游戏更新后格式变了。");
    }

    private void DrawReplay()
    {
        if (presetLibrary is not { } library) { WrappedPresetText(presetNotice); return; }
        if (!replayListed) ListReplays();
        PollReplay();
        WrappedPresetText("从副本录像里找出敌人和场地用过的特效，勾选后直接加入预设。只读取录像文件，不用打开回放。");
        bool busy = IsBusy();
        if (busy) WrappedPresetText("正在录制或整理，结束后再用这一页。");
        ImGui.BeginDisabled(busy);
        DrawReplayChoice();
        if (replayNotice.Length > 0) WrappedPresetText(replayNotice);
        if (replayResult is { } result) DrawReplayResult(library, result);
        ImGui.EndDisabled();
    }

    private void DrawReplayChoice()
    {
        ImGui.SetNextItemWidth(-1);
        if (ImGui.BeginCombo("###replayFile", replayListing != null ? "正在查找录像…" : replayChosen == null ? "没有找到录像" : replayChosenLabel))
        {
            for (int i = 0; i < replayFiles.Length; i++)
                if (ImGui.Selectable($"{replayFiles[i].Label}###replay{i}", replayFiles[i].Info == replayChosen)) (replayChosen, replayChosenLabel) = replayFiles[i];
            ImGui.EndCombo();
        }
        if (replayReading != null)
        {
            ImGui.TextUnformatted("正在读取…");
            ImGui.SameLine();
            if (ImGui.SmallButton("取消###replayCancel")) StopReplayReading();
            return;
        }
        ImGui.BeginDisabled(replayChosen == null);
        if (ImGui.Button("读取###replayRead") && replayChosen is { } chosen) ReadReplay(chosen);
        ImGui.EndDisabled();
        ImGui.SameLine();
        if (ImGui.Button("其他文件…###replayOther"))
            savedDialogs.OpenFileDialog("选择副本录像", ".dat", (bool accepted, string file) =>
            {
                if (!accepted) return;
                try
                {
                    if (ReplayPick.Describe(file) is { } info) { ChooseReplay(info); replayNotice = ""; }
                    else replayNotice = "这不是副本录像文件。";
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { replayNotice = "无法打开这个文件。" + e.Message; }
            });
        ImGui.SameLine();
        if (ImGui.Button("刷新列表###replayRefresh")) ListReplays();
    }

    private void DrawReplayResult(PresetLibrary library, ReplayResult result)
    {
        if (!ReferenceEquals(replayOwnedOf, library.Presets))
        {
            replayOwnedOf = library.Presets;
            replayOwned = library.Presets.ToDictionary(p => p.Path, p => p.Group, StringComparer.Ordinal);
            replayPicked.RemoveWhere(replayOwned.ContainsKey);
        }
        ImGui.Separator();
        ImGui.TextUnformatted(FormattableString.Invariant($"{result.Duty}　{result.Date:yyyy-MM-dd HH:mm}　{result.Pulls} 次开怪"));
        foreach (string problem in result.Problems) WrappedPresetText("注意：" + problem);
        for (int i = 0; i < result.Kinds.Length; i++)
        {
            string kind = result.Kinds[i];
            bool on = !replayHidden.Contains(kind);
            if (i % 5 != 0) ImGui.SameLine();
            if (ImGui.Checkbox($"{kind}###replayKind{i}", ref on)) { if (on) replayHidden.Remove(kind); else replayHidden.Add(kind); }
        }
        ImGui.SetNextItemWidth(200);
        ImGui.InputTextWithHint("###replaySearch", "搜技能名、机关或路径", ref replaySearch, 128);
        ImGui.SameLine();
        ImGui.Checkbox("只看还没有预设的###replayFresh", ref replayFresh);
        string search = replaySearch.Trim().ToLowerInvariant();
        var shown = result.Rows.Where(r => !replayHidden.Contains(r.Kind) && (!replayFresh || r.Entry == null || !replayOwned.ContainsKey(r.Entry.Path)) &&
            (search.Length == 0 || r.Search.Contains(search, StringComparison.Ordinal))).ToArray();
        if (ImGui.SmallButton("勾选显示的全部###replayAll"))
            foreach (var r in shown) if (r.Entry is { } e && !replayOwned.ContainsKey(e.Path)) replayPicked.Add(e.Path);
        ImGui.SameLine();
        if (ImGui.SmallButton("清空勾选###replayNone")) replayPicked.Clear();
        ImGui.SameLine();
        ImGui.TextDisabled($"显示 {shown.Length} 个");
        if (ImGui.BeginChild("##replayList", new Vector2(-1, ImGui.GetTextLineHeightWithSpacing() * 14), true, ImGuiWindowFlags.HorizontalScrollbar))
        {
            if (shown.Length == 0) ImGui.TextDisabled("没有符合条件的特效");
            else if (ImGui.BeginTable("##replayTable", 6, ImGuiTableFlags.RowBg | ImGuiTableFlags.SizingFixedFit))
            {
                foreach (string title in new[] { "选", "类型", "名称", "次数", "首次出现", "说明" }) ImGui.TableSetupColumn(title);
                ImGui.TableHeadersRow();
                for (int i = 0; i < shown.Length; i++) DrawReplayRow(shown[i], i);
                ImGui.EndTable();
            }
        }
        ImGui.EndChild();
        ImGui.SetNextItemWidth(220);
        ImGui.InputText("加入分组###replayGroup", ref replayGroup, PresetLibrary.MaxGroupLength * 4 + 1);
        ImGui.BeginDisabled(replayPicked.Count == 0 || replayGroup.Trim().Length == 0);
        if (ImGui.Button($"加入预设（{replayPicked.Count} 个）###replayAdd")) AddReplayPresets(library, result);
        ImGui.EndDisabled();
    }

    private void DrawReplayRow(ReplayRow row, int index)
    {
        string? path = row.Entry?.Path, group = path == null ? null : replayOwned.GetValueOrDefault(path);
        ImGui.PushID(index);
        ImGui.TableNextRow();
        ImGui.TableNextColumn();
        bool on = path != null && replayPicked.Contains(path);
        ImGui.BeginDisabled(path == null || group != null);
        if (ImGui.Checkbox("###pick", ref on) && path != null) { if (on) replayPicked.Add(path); else replayPicked.Remove(path); }
        ImGui.EndDisabled();
        ImGui.TableNextColumn();
        ImGui.TextUnformatted(row.Kind);
        ImGui.TableNextColumn();
        ImGui.TextUnformatted(row.Name);
        if (ImGui.IsItemHovered())
        {
            ImGui.BeginTooltip();
            ImGui.PushTextWrapPos(ImGui.GetFontSize() * 32);
            ImGui.TextUnformatted(row.Detail);
            ImGui.PopTextWrapPos();
            ImGui.EndTooltip();
        }
        ImGui.TableNextColumn();
        ImGui.TextUnformatted(row.Count > 0 ? row.Count.ToString() : "—");
        ImGui.TableNextColumn();
        ImGui.TextUnformatted(row.First.Length > 0 ? row.First : "—");
        ImGui.TableNextColumn();
        if (group != null) ImGui.TextDisabled($"已有预设（在「{group}」）");
        else ImGui.TextUnformatted(row.Info);
        ImGui.PopID();
    }

    // Then on to the batch, with just these ticked.
    private void AddReplayPresets(PresetLibrary library, ReplayResult result)
    {
        try
        {
            var chosen = result.Rows.Where(r => r.Entry != null && replayPicked.Contains(r.Entry.Path)).Select(r => ReplayPick.ToPreset(r.Entry!, replayGroup)).DistinctBy(p => p.Path).ToArray();
            var (group, added) = library.AddAll(replayGroup, chosen);
            replayPicked.Clear();
            SyncPresetSelection(library, presetGroup);
            batchPicked.Clear();
            foreach (var preset in added.Where(p => BatchProblem(p) == null)) batchPicked.Add(preset.Path);
            batchGroup = group;
            batchNotice = $"从录像加入了 {added.Count} 个预设，已经勾好。先逐个试播、调好镜头，再开始录制。";
            replayNotice = "";
            selectBatchTab = true;
        }
        catch (Exception error) { replayNotice = "没有加入。" + error.GetBaseException().Message; }
    }
}
