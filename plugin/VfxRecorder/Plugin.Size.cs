using Dalamud.Bindings.ImGui;
using GameAction = Lumina.Excel.Sheets.Action;

namespace VfxRecorder;

public sealed partial class Plugin
{
    private Dictionary<uint, (int Range, int Shape)[]>? omenUses;
    private readonly Dictionary<string, (int Range, int Actions)[]> effectRanges = [];
    private double? sizeDraft, heightDraft;
    private string sizeDraftPath = "";
    private (string Path, EffectScale Size)? resizeRequest;

    private bool IsAreaMarker(string path) => IdsOf(path) is [{ Sheet: "Omen" }, ..];

    // What the game's actions enlarge this marker to.
    private (int Range, int Actions)[] RangesOf(string path)
    {
        if (effectRanges.TryGetValue(path, out var known)) return known;
        (int, int)[] found = [];
        try
        {
            omenUses ??= presetData.GetExcelSheet<GameAction>().Where(a => a.Omen.RowId != 0)
                .GroupBy(a => a.Omen.RowId).ToDictionary(g => g.Key, g => g.Select(a => ((int)a.EffectRange, (int)a.CastType)).ToArray());
            found = EffectSize.Ranges(IdsOf(path).Where(i => i.Sheet == "Omen").SelectMany(i => omenUses.GetValueOrDefault(i.Row) ?? []));
        }
        catch (Exception error) { log.Warning(error, "Could not read the ranges of the area markers"); }
        return effectRanges[path] = found;
    }

    private double SizeFor(EffectPreset preset) => preset.Size ?? (RangesOf(preset.Path) is [var usual, ..] ? usual.Range : 1);

    private EffectScale ScaleFor(EffectPreset preset) => new(SizeFor(preset), preset.Height ?? SizeFor(preset));

    private void DrawSize(EffectPreset preset, bool busy)
    {
        bool marker = IsAreaMarker(preset.Path);
        var ranges = RangesOf(preset.Path);
        if (sizeDraftPath != preset.Path) (sizeDraft, heightDraft, sizeDraftPath) = (null, null, preset.Path);
        float size = (float)(sizeDraft ?? SizeFor(preset));
        ImGui.BeginDisabled(busy || editorSeen && !canResize);
        ImGui.SetNextItemWidth(120);
        if (ImGui.InputFloat(marker ? "范围半径（米）" : "放大倍率", ref size, marker ? 1 : 0.5f, 5, "%.1f")) sizeDraft = size;
        if (ImGui.IsItemDeactivatedAfterEdit() && sizeDraft is { } typed) SetSize(preset, typed, preset.Height);
        if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
            ImGui.SetTooltip(marker ? "地面范围特效的原始半径约 1 米，由游戏按技能范围放大。填技能的范围，录出来就是实战大小。\n直线、十字类还有单独的宽度，这里只能整体放大。"
                : "这类特效通常已经是实战大小，一般保持 1 倍。");
        foreach (var (range, actions) in ranges.Take(6))
        {
            ImGui.SameLine();
            if (ImGui.SmallButton($"{range} 米###range{range}")) SetSize(preset, range, preset.Height);
            if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled)) ImGui.SetTooltip($"游戏里有 {actions} 个技能用这个范围。");
        }
        ImGui.EndDisabled();
        ImGui.SameLine();
        ImGui.TextDisabled(preset.Size != null ? "已记在预设里" : ranges.Length > 0 ? "推荐：最常见的范围" : marker ? "没有查到技能范围" : "原始大小");
        float tall = (float)(heightDraft ?? preset.Height ?? SizeFor(preset));
        ImGui.BeginDisabled(busy || editorSeen && !canResize);
        ImGui.SetNextItemWidth(120);
        if (ImGui.InputFloat("高度倍率", ref tall, 0.5f, 5, "%.1f")) heightDraft = tall;
        if (ImGui.IsItemDeactivatedAfterEdit() && heightDraft is { } high) SetSize(preset, SizeFor(preset), high);
        if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
            ImGui.SetTooltip("特效竖直方向放大多少。贴地的范围提示看不出差别；塔、光柱等有高度的特效，看起来被压扁或拉长时再调。");
        ImGui.SameLine();
        ImGui.BeginDisabled(preset.Height == null);
        if (ImGui.SmallButton("跟随大小")) SetSize(preset, SizeFor(preset), null);
        ImGui.EndDisabled();
        ImGui.EndDisabled();
        if (editorSeen && playError == null && !canResize) ImGui.TextDisabled("这个版本的 VFXEditor 不能调整大小，按原始大小播放。");
    }

    private void SetSize(EffectPreset preset, double size, double? height)
    {
        sizeDraft = heightDraft = null;
        if (presetLibrary is not { } library) return;
        if (EffectSize.Valid(size) is not { } valid || height != null && EffectSize.Valid(height) == null)
        {
            playNotice = FormattableString.Invariant($"大小要在 {EffectSize.Least} 到 {EffectSize.Most} 之间。");
            return;
        }
        try
        {
            library.SetSize(preset.Path, valid, height);
            SyncPresetSelection(library, presetGroup);
            playNotice = "";
            resizeRequest = (preset.Path, new(valid, height ?? valid));   // also what is on screen
        }
        catch (Exception error) { playNotice = "无法保存大小。" + error.Message; }
    }
}
