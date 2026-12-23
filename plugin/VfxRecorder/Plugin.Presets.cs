using System.Numerics;
using Dalamud.Bindings.ImGui;

namespace VfxRecorder;

public sealed partial class Plugin
{
    private enum PresetAction { Add, Edit, Remove, AddGroup, RenameGroup, RemoveGroup }
    private const string PresetPopupId = "###vfx-preset-action";
    private PresetLibrary? presetLibrary;
    private string presetGroup = PresetLibrary.DefaultGroup;
    private volatile EffectPreset? pickedPreset;
    private string presetNotice = "";
    private readonly Dictionary<string, string> presetInspections = new(StringComparer.Ordinal);

    private PresetAction presetAction;
    private string draftPath = "", draftName = "", draftNote = "", draftGroup = "";
    private string originalGroup = "";
    private string formError = "";

    // An empty group or an unverified AVFX has no capture target. The legacy tower
    // switch only describes a supported target after SelectedPresetCanRecord passes.
    private bool SelectedPresetCanRecord => pickedPreset?.CaptureKind switch
    {
        PresetCaptureKind.Fan => !selectTower,
        PresetCaptureKind.Tower => selectTower,
        _ => false,
    };

    private void InitializePresets()
    {
        try
        {
            var library = new PresetLibrary(pi.ConfigDirectory.FullName);
            previewCameras = new PreviewCameras(pi.ConfigDirectory.FullName);
            presetLibrary = library;
            var saved = library.Presets.FirstOrDefault(p => p.Path == library.SelectedPath);
            SyncPresetSelection(library, saved?.Group ?? PresetLibrary.DefaultGroup);
        }
        catch (Exception error)
        {
            presetNotice = $"无法打开本地预设库。{error.Message}";
            log.Warning(error, "Cannot initialize the effect preset library");
        }
    }

    private void SyncPresetSelection(PresetLibrary library, string group)
    {
        presetGroup = group;
        pickedPreset = library.Presets.FirstOrDefault(p => p.Path == library.SelectedPath && p.Group == group);
        switch (pickedPreset?.CaptureKind)
        {
            case PresetCaptureKind.Fan: selectTower = false; break;
            case PresetCaptureKind.Tower: selectTower = true; break;
        }
    }

    private bool ChooseBuiltinPreset(bool tower)
    {
        if (presetLibrary is not { } library) return false;
        string path = tower ? PresetLibrary.TowerPath : PresetLibrary.FanPath;
        var existing = library.Presets.FirstOrDefault(p => p.Path == path);
        try
        {
            if (existing == null)
            {
                var restored = PresetLibrary.Builtin(tower);
                library.SavePreset(path, restored.Name, restored.Note, restored.Group, select: true);
                presetNotice = $"已恢复内置预设「{restored.Name}」。";
            }
            else
            {
                library.Select(path);
                presetNotice = "";
            }
            SyncPresetSelection(library, existing?.Group ?? PresetLibrary.DefaultGroup);
            return SelectedPresetCanRecord;
        }
        catch (Exception error)
        {
            pickedPreset = null;
            presetNotice = $"无法选中录制预设。{error.Message}";
            return false;
        }
    }

    private void PickPreset(PresetLibrary library, string group, EffectPreset? target)
    {
        try
        {
            if (target != null) library.Select(target.Path);
            SyncPresetSelection(library, group);
            presetNotice = "";
        }
        catch (Exception error)
        {
            pickedPreset = null;
            presetNotice = $"无法切换预设，请重新选择。{error.Message}";
        }
    }

    private void DrawPresetPicker()
    {
        if (presetLibrary is not { } library)
        {
            WrappedPresetText(presetNotice);
            return;
        }

        // Everything but playback is locked during work (S11b): the effect has to be played for it.
        bool busy = IsBusy();
        ImGui.BeginDisabled(busy);
        DrawPresetGroups(library);
        DrawPresetChoices(library);
        ImGui.EndDisabled();
        if (pickedPreset is { } selected) DrawPresetDetails(selected, busy);
        else WrappedPresetText("请在当前分组选择预设。空分组可通过「管理与分享」添加预设。");
        ImGui.BeginDisabled(busy);
        if (ImGui.CollapsingHeader("管理与分享")) DrawPresetManagement(library);
        DrawPresetForm(library);
        ImGui.EndDisabled();
        if (library.LoadWarning.Length != 0) WrappedPresetText(library.LoadWarning);
        if (presetNotice.Length != 0) WrappedPresetText(presetNotice);
    }

    private void DrawPresetGroups(PresetLibrary library)
    {
        ImGui.SetNextItemWidth(-ImGui.GetFrameHeight() * 3);
        if (ImGui.BeginCombo("分组##preset-filter", VisiblePresetLabel(presetGroup)))
        {
            for (int index = 0; index < library.Groups.Count; index++)
            {
                string group = library.Groups[index];
                bool current = group == presetGroup;
                ImGui.PushID(index);
                if (ImGui.Selectable(VisiblePresetLabel(group) + "###group", current))
                {
                    var target = library.Presets.FirstOrDefault(p => p.Group == group && p.Path == library.SelectedPath)
                        ?? library.Presets.FirstOrDefault(p => p.Group == group);
                    PickPreset(library, group, target);
                }
                if (current) ImGui.SetItemDefaultFocus();
                ImGui.PopID();
            }
            ImGui.EndCombo();
        }
    }

    private void DrawPresetChoices(PresetLibrary library)
    {
        string preview = pickedPreset == null ? "选择预设…" : PresetRowLabel(pickedPreset);
        ImGui.SetNextItemWidth(-ImGui.GetFrameHeight() * 3);
        float previewWidth = ImGui.CalcItemWidth() - ImGui.GetFrameHeight() - ImGui.GetStyle().FramePadding.X * 2;
        if (ImGui.BeginCombo("预设##effect", preview))
        {
            bool any = false;
            foreach (var item in library.Presets)
            {
                if (item.Group != presetGroup) continue;
                any = true;
                ImGui.PushID(item.Path);
                bool current = item.Path == pickedPreset?.Path;
                if (ImGui.Selectable(PresetRowLabel(item) + "###preset", current)) PickPreset(library, item.Group, item);
                if (current) ImGui.SetItemDefaultFocus();
                if (ImGui.IsItemHovered())
                {
                    ImGui.BeginTooltip();
                    ImGui.PushTextWrapPos(ImGui.GetCursorPosX() + ImGui.GetFontSize() * 30);
                    if (item.Note.Length > 0) ImGui.TextUnformatted(item.Note);
                    ImGui.TextUnformatted(item.Path);
                    ImGui.PopTextWrapPos();
                    ImGui.EndTooltip();
                }
                ImGui.PopID();
            }
            if (!any) ImGui.TextUnformatted("此分组尚无预设");
            ImGui.EndCombo();
        }
        if (pickedPreset is { Note.Length: > 0 } currentPreset &&
            (currentPreset.Note.Length > 48 || currentPreset.Note.Contains('\n') || ImGui.CalcTextSize(preview).X > previewWidth) &&
            ImGui.TreeNode("完整备注"))
        {
            WrappedPresetText(currentPreset.Note);
            ImGui.TreePop();
        }
    }

    private void DrawPresetDetails(EffectPreset selected, bool busy)
    {
        WrappedPresetText(selected.Parts is { } parts ? string.Join("\n", parts.Select(p => p.Path).Distinct()) : selected.Path);
        DrawPlayback(selected, busy);
        WrappedPresetText(selected.CaptureKind switch
        {
            PresetCaptureKind.Tower => "在下面验证后录制。固定机位，只播放一个 m0119 分摊塔地面预览。",
            PresetCaptureKind.Fan => "在下面验证后录制。固定机位，让蓝扇从出现到消失都在画面里。",
            _ => "待验证。可以在下面采样，检查播放时出现的绘制差异。",
        });
        if (selected.IsSet) return;   // no file of its own to read
        ImGui.BeginDisabled(busy);
        DrawPresetTextures(selected);
        ImGui.EndDisabled();
    }

    private void DrawPresetManagement(PresetLibrary library)
    {
        if (ImGui.Button("添加预设")) OpenPresetForm(PresetAction.Add);
        ImGui.SameLine();
        ImGui.BeginDisabled(pickedPreset == null);
        if (ImGui.Button("编辑预设")) OpenPresetForm(PresetAction.Edit);
        ImGui.SameLine();
        if (ImGui.Button("移除预设")) OpenPresetForm(PresetAction.Remove);
        ImGui.EndDisabled();

        if (ImGui.Button("新建分组")) OpenPresetForm(PresetAction.AddGroup);
        ImGui.SameLine();
        ImGui.BeginDisabled(presetGroup == PresetLibrary.DefaultGroup);
        if (ImGui.Button("重命名分组")) OpenPresetForm(PresetAction.RenameGroup);
        ImGui.SameLine();
        if (ImGui.Button("删除分组")) OpenPresetForm(PresetAction.RemoveGroup);
        ImGui.EndDisabled();

        if (ImGui.Button("导入 JSON…")) ImportPresetPack(library);
        ImGui.SameLine();
        if (ImGui.Button("导出 JSON…")) ImGui.OpenPopup("preset-export-options");
        if (ImGui.BeginPopup("preset-export-options"))
        {
            if (ImGui.MenuItem("导出选中预设", "", false, pickedPreset != null) && pickedPreset is { } item)
                ExportPresetPack(library, [item.Path], [], "vfx-preset");
            if (ImGui.MenuItem("导出当前分组"))
                ExportPresetPack(library, library.Presets.Where(p => p.Group == presetGroup).Select(p => p.Path).ToArray(),
                    [presetGroup], "vfx-preset-group");
            if (ImGui.MenuItem("导出整个预设库"))
                ExportPresetPack(library, library.Presets.Select(p => p.Path).ToArray(), library.Groups.ToArray(), "vfx-presets");
            ImGui.EndPopup();
        }
    }

    // User names can contain ImGui's hidden-ID separator. Only escape it in
    // widget captions; the exact text is kept in the editor and the shared JSON.
    private static string VisiblePresetLabel(string text) => text.Contains("##") ? text.Replace("#", "＃") : text;

    private static string PresetRowLabel(EffectPreset item)
    {
        if (item.Note.Length == 0) return VisiblePresetLabel(item.Name);
        int newline = item.Note.IndexOf('\n');
        int length = Math.Min(newline < 0 ? item.Note.Length : newline, 48);
        if (length > 0 && char.IsHighSurrogate(item.Note[length - 1])) length--;
        string brief = item.Note[..length] + (length < item.Note.Length ? "…" : "");
        return VisiblePresetLabel($"{item.Name}　·　{brief}");
    }

    private static void WrappedPresetText(string text)
    {
        ImGui.PushTextWrapPos();
        ImGui.TextUnformatted(text);
        ImGui.PopTextWrapPos();
    }

    private string PresetFormTitle => (presetAction switch
    {
        PresetAction.Add => "添加预设",
        PresetAction.Edit => "编辑预设",
        PresetAction.Remove => "移除预设",
        PresetAction.AddGroup => "新建分组",
        PresetAction.RenameGroup => "重命名分组",
        _ => "删除分组",
    }) + PresetPopupId;

    private void OpenPresetForm(PresetAction action)
    {
        presetAction = action;
        var target = action is PresetAction.Edit or PresetAction.Remove ? pickedPreset : null;
        draftPath = target?.Path ?? "";
        draftName = target?.Name ?? (action == PresetAction.RenameGroup ? presetGroup : "");
        draftNote = target?.Note ?? "";
        draftGroup = target?.Group ?? presetGroup;
        originalGroup = presetGroup;
        formError = "";
        ImGui.OpenPopup(PresetFormTitle);
    }

    private void DrawPresetForm(PresetLibrary library)
    {
        ImGui.SetNextWindowSize(new Vector2(ImGui.GetFontSize() * 30, 0), ImGuiCond.Appearing);
        if (!ImGui.BeginPopupModal(PresetFormTitle, ImGuiWindowFlags.AlwaysAutoResize)) return;
        if (presetAction is PresetAction.Add or PresetAction.Edit)
        {
            if (presetAction == PresetAction.Add)
                ImGui.InputText("AVFX 路径", ref draftPath, PresetLibrary.MaxPathLength + 1);
            else WrappedPresetText(draftPath);
            ImGui.InputText("显示名称", ref draftName, PresetLibrary.MaxNameLength * 4 + 1);
            ImGui.InputTextMultiline("备注", ref draftNote, PresetLibrary.MaxNoteLength * 4 + 1,
                new Vector2(0, ImGui.GetTextLineHeightWithSpacing() * 4));
            if (ImGui.BeginCombo("所属分组", VisiblePresetLabel(draftGroup)))
            {
                for (int index = 0; index < library.Groups.Count; index++)
                {
                    string group = library.Groups[index];
                    ImGui.PushID(index);
                    if (ImGui.Selectable(VisiblePresetLabel(group) + "###edit-group", group == draftGroup)) draftGroup = group;
                    ImGui.PopID();
                }
                ImGui.EndCombo();
            }
        }
        else if (presetAction is PresetAction.AddGroup or PresetAction.RenameGroup)
            ImGui.InputText("分组名称", ref draftName, PresetLibrary.MaxGroupLength * 4 + 1);
        else if (presetAction == PresetAction.Remove)
        {
            WrappedPresetText($"从本地预设库移除「{draftName}」？已有录制会保留。");
            WrappedPresetText(draftPath);
        }
        else WrappedPresetText($"删除「{originalGroup}」？组内预设和备注都会保留，并移入「{PresetLibrary.DefaultGroup}」。");

        if (formError.Length != 0) WrappedPresetText(formError);
        bool remove = presetAction is PresetAction.Remove or PresetAction.RemoveGroup;
        if (ImGui.Button(remove ? "确认移除" : "保存") && CommitPresetForm(library)) ImGui.CloseCurrentPopup();
        ImGui.SameLine();
        if (ImGui.Button("取消")) ImGui.CloseCurrentPopup();
        ImGui.EndPopup();
    }

    private bool CommitPresetForm(PresetLibrary library)
    {
        try
        {
            switch (presetAction)
            {
                case PresetAction.Add:
                case PresetAction.Edit:
                    string path = PresetLibrary.NormalizePath(draftPath);
                    if (presetAction == PresetAction.Add && library.Presets.Any(p => p.Path == path))
                        throw new InvalidDataException("此 AVFX 路径已在库中。请选中原预设后编辑。");
                    library.SavePreset(path, draftName, draftNote, draftGroup, select: true);
                    SyncPresetSelection(library, draftGroup);
                    presetNotice = $"已保存「{pickedPreset?.Name}」。";
                    break;
                case PresetAction.Remove:
                    library.RemovePreset(draftPath);
                    presetInspections.Remove(draftPath);
                    SyncPresetSelection(library, originalGroup);
                    presetNotice = $"已移除「{draftName}」。";
                    break;
                case PresetAction.AddGroup:
                    library.AddGroup(draftName);
                    SyncPresetSelection(library, draftName.Trim());
                    presetNotice = $"已创建「{presetGroup}」。";
                    break;
                case PresetAction.RenameGroup:
                    library.RenameGroup(originalGroup, draftName);
                    SyncPresetSelection(library, draftName.Trim());
                    presetNotice = $"分组已改名为「{presetGroup}」。";
                    break;
                case PresetAction.RemoveGroup:
                    library.DeleteGroup(originalGroup);
                    SyncPresetSelection(library, PresetLibrary.DefaultGroup);
                    presetNotice = $"已删除「{originalGroup}」，组内预设已移入「{presetGroup}」。";
                    break;
            }
            return true;
        }
        catch (Exception error)
        {
            formError = error.Message;
            return false;
        }
    }

    private void ImportPresetPack(PresetLibrary library)
    {
        savedDialogs.OpenFileDialog("导入特效预设包", ".json", (bool accepted, string file) =>
        {
            if (!accepted) return;
            if (IsBusy()) { presetNotice = "请等当前录制或整理结束后再导入。"; return; }
            try
            {
                presetNotice = library.ImportFile(file);
                SyncPresetSelection(library, presetGroup);
            }
            catch (Exception error) { presetNotice = $"导入失败。{error.Message}"; }
        });
    }

    private void ExportPresetPack(PresetLibrary library, string[] paths, string[] groups, string name)
    {
        savedDialogs.SaveFileDialog("导出特效预设包", ".json", name, ".json", (bool accepted, string file) =>
        {
            if (!accepted) return;
            try
            {
                library.ExportFile(file, paths, groups);
                presetNotice = $"已导出 {paths.Length} 个预设到 {file}";
            }
            catch (Exception error) { presetNotice = $"导出失败。{error.Message}"; }
        });
    }
}
