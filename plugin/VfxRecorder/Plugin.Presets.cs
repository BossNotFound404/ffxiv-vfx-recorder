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

    // User names can contain ImGui's hidden-ID separator. Only escape it in
    // widget captions; the exact text is kept in the editor and the shared JSON.
    private static string VisiblePresetLabel(string text) => text.Contains("##") ? text.Replace("#", "＃") : text;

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
