using Dalamud.Bindings.ImGui;
using GameAction = Lumina.Excel.Sheets.Action;
using Omen = Lumina.Excel.Sheets.Omen;

namespace VfxRecorder;

public sealed partial class Plugin
{
    private Dictionary<uint, (int Range, int Shape, int Width)[]>? omenUses;
    private readonly Dictionary<string, MarkerInfo?> markers = [];
    private double? sizeDraft, widthDraft, heightDraft;
    private string sizeDraftPath = "";
    private (string Path, EffectScale Size)? resizeRequest;

    // What the game's actions make of an area marker; null for any other effect.
    private MarkerInfo? MarkerOf(string path)
    {
        if (markers.TryGetValue(path, out var known)) return known;
        MarkerInfo? found = null;
        try
        {
            var rows = IdsOf(path).Where(i => i.Sheet == "Omen").Select(i => i.Row).ToArray();
            if (rows.Length > 0)
            {
                found = new(MarkerShape.Round, [], new(true));
                omenUses ??= presetData.GetExcelSheet<GameAction>().Where(a => a.Omen.RowId != 0).GroupBy(a => a.Omen.RowId)
                    .ToDictionary(g => g.Key, g => g.Select(a => ((int)a.EffectRange, EffectSize.ShapeOf(a.Omen.ValueNullable?.Type ?? 0, a.CastType), (int)a.XAxisModifier)).ToArray());
                var omens = presetData.GetExcelSheet<Omen>();
                found = EffectSize.Read(rows.SelectMany(r => omenUses.GetValueOrDefault(r) ?? []), 
                    MarkerHeight.Of(rows.Select(r => (HeightOf(omens.GetRow(r)), omenUses.GetValueOrDefault(r)?.Length ?? 0))));
            }
        }
        catch (Exception error) { log.Warning(error, "Could not read the ranges of the area markers"); }
        return markers[path] = found;
    }

    // The limit is a column the sheet's description has no name for yet.
    private static MarkerHeight HeightOf(Omen row) => new(row.RestrictYScale, row.ExcelPage.ReadInt8(row.RowOffset + 9));

    private EffectDimensions DimensionsFor(EffectPreset preset) => EffectSize.For(MarkerOf(preset.Path), preset.Size, preset.Width, preset.Height);

    // Only what is placed in the scene can be enlarged.
    private EffectScale ScaleFor(EffectPreset preset) => SpawnFor(preset) == PresetSpawn.Ground && !preset.IsSet ? DimensionsFor(preset).Scale : EffectScale.One;

    private void DrawSize(EffectPreset preset, bool busy)
    {
        var marker = MarkerOf(preset.Path);
        var now = DimensionsFor(preset);
        bool wide = now.Width != null;
        if (sizeDraftPath != preset.Path) (sizeDraft, widthDraft, heightDraft, sizeDraftPath) = (null, null, null, preset.Path);
        ImGui.BeginDisabled(busy || editorSeen && !canResize);
        if (DrawNumber(marker == null ? "放大倍率" : wide ? "长（米）" : "范围半径（米）", now.Size, marker == null ? 0.5f : 1, ref sizeDraft) is { } typed)
            SetSize(preset, typed, now.Width, preset.Height);
        if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
            ImGui.SetTooltip(marker == null ? "这类特效通常已经是实战大小，一般保持 1 倍。"
                : "原始特效很小，由游戏按技能范围放大。填技能的范围，录出来就是实战大小。\n部分技能的范围从施放者的判定圈边缘算起，实战里会再大一点。");
        if (wide)
        {
            ImGui.SameLine();
            if (DrawNumber("宽（米）", now.Width!.Value, 1, ref widthDraft) is { } across) SetSize(preset, now.Size, across, preset.Height);
        }
        var usual = marker?.Usual ?? [];
        foreach (var reach in usual.Take(6))
        {
            if (!wide || reach != usual[0]) ImGui.SameLine();
            if (ImGui.SmallButton(wide ? $"{reach.Range} × {reach.Width} 米###reach{reach.Range}x{reach.Width}" : $"{reach.Range} 米###reach{reach.Range}"))
                SetSize(preset, reach.Range, wide ? reach.Width : null, preset.Height);
            if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled)) ImGui.SetTooltip($"游戏里有 {reach.Actions} 个技能用这个范围。");
        }
        ImGui.EndDisabled();
        if (!wide || usual.Length > 0) ImGui.SameLine();
        ImGui.TextDisabled(preset.Size != null && (!wide || preset.Width != null) ? "已记在预设里" : usual.Length > 0 ? "推荐：最常见的范围" :
            marker == null ? "原始大小" : wide ? "没有可推荐的长宽，请自己填" : "没有查到技能范围");
        if (marker?.Shape == MarkerShape.Cross) ImGui.TextDisabled(canArrange ? "十字由两条拼成，会一起放出来。长度从中心往外算。" : "十字由两条拼成，这个版本的 VFXEditor 只能放出一条。");

        ImGui.BeginDisabled(busy || editorSeen && !canResize);
        if (DrawNumber("高度倍率", now.Height, 0.5f, ref heightDraft) is { } high) SetSize(preset, now.Size, now.Width, high);
        if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
            ImGui.SetTooltip(marker == null ? "特效竖直方向放大多少，默认和放大倍率一样。"
                : "特效竖直方向放大多少。默认按游戏的算法：跟着范围变，大多数到 7.2 倍为止。\n实战里地面有高低差时，游戏还会再加高。");
        ImGui.SameLine();
        ImGui.BeginDisabled(preset.Height == null);
        if (ImGui.SmallButton("恢复默认###height")) SetSize(preset, now.Size, now.Width, null);
        ImGui.EndDisabled();
        ImGui.EndDisabled();
        if (marker != null)
        {
            ImGui.SameLine();
            ImGui.TextDisabled(preset.Height != null ? "已记在预设里" : "按游戏的算法");
        }
        if (editorSeen && playError == null && !canResize) ImGui.TextDisabled("这个版本的 VFXEditor 不能调整大小，按原始大小播放。");
    }

    // The number once it has been entered, null until then.
    private static double? DrawNumber(string label, double value, float step, ref double? draft)
    {
        float shown = (float)(draft ?? value);
        ImGui.SetNextItemWidth(120);
        if (ImGui.InputFloat(label, ref shown, step, 5, "%.1f")) draft = shown;
        return ImGui.IsItemDeactivatedAfterEdit() ? draft : null;
    }

    private void SetSize(EffectPreset preset, double size, double? width, double? height)
    {
        sizeDraft = widthDraft = heightDraft = null;
        if (presetLibrary is not { } library) return;
        if (EffectSize.Valid(size) is not { } valid || width != null && EffectSize.Valid(width) == null || height != null && EffectSize.Valid(height) == null)
        {
            playNotice = FormattableString.Invariant($"大小要在 {EffectSize.Least} 到 {EffectSize.Most} 之间。");
            return;
        }
        try
        {
            library.SetSize(preset.Path, valid, width, height);
            SyncPresetSelection(library, presetGroup);
            playNotice = "";
            resizeRequest = (preset.Path, EffectSize.For(MarkerOf(preset.Path), valid, width, height).Scale);   // also what is on screen
        }
        catch (Exception error) { playNotice = "无法保存大小。" + error.Message; }
    }
}
