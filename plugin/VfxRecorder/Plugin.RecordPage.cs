using System.Numerics;
using Dalamud.Bindings.ImGui;

namespace VfxRecorder;

// R10: the page most work is done on. Find an effect, look at it, press one button. The button runs
// a batch of one with the camera as it is; the steps by hand are still there below.
public sealed partial class Plugin
{
    private static readonly Vector4 Heading = new(0.55f, 0.8f, 1f, 1), Good = new(0.5f, 0.9f, 0.5f, 1), Attention = new(1f, 0.6f, 0.2f, 1);

    private string effectSearch = "";
    private bool effectFresh, effectEverywhere;
    private bool selectRecordTab, selectReplayTab, selectSettingsTab;
    private PresetAction? wantedForm;       // a form opens beside the list, not in the menu that asked for it
    private volatile BatchQueue? oneTake;   // the batch of one of the button; kept for its result
    private BatchQueue? batchBefore;        // what the batch page showed
    private volatile bool inStudio;

    private Task<(string Folder, string Problem)>? captureCheck;
    private long captureCheckTicks = long.MinValue;
    private string? captureFolder, captureProblem;   // both null: not known yet

    private bool OneTakeRunning => batch is { Finished: false } queue && ReferenceEquals(queue, oneTake);

    // What recording needs. Looking for the extension goes through every module of the game: not while drawing.
    private void CheckNeeds()
    {
        if (captureCheck is { IsCompleted: true } done)
        {
            captureCheck = null;
            var (folder, problem) = done.GetAwaiter().GetResult();   // does not throw
            captureFolder = problem.Length == 0 ? folder : null;
            captureProblem = problem.Length == 0 ? null : problem;
        }
        if (captureCheck == null && Environment.TickCount64 - 10_000 > captureCheckTicks)
        {
            captureCheckTicks = Environment.TickCount64;
            captureCheck = Task.Run(() => (CaptureFolder(out string folder, out string problem) ? folder : "", problem));
        }
        if (!ffmpegAsked && client.IsLoggedIn) AskForFfmpeg();
        PollFfmpeg();
    }

    private void DrawNeeds()
    {
        DrawNeed(captureFolder != null ? true : captureProblem != null ? false : null, "采集扩展", captureProblem ?? "录制用的 ReShade 扩展。");
        ImGui.SameLine();
        DrawNeed(!editorSeen ? null : playError == null, "特效播放", playError ?? (UseOwn ? "由录制器自己播放，不需要 VFXEditor。" : "由 VFXEditor 播放，它的窗口不用打开。"));
        ImGui.SameLine();
        DrawNeed(inStudio ? true : null, inStudio ? "在摄影棚里" : "不在摄影棚",
            inStudio ? "干净的背景，适合录素材。" : "不在摄影棚也能录，但周围的特效可能混进来。用 /rtstudio 打开绿幕插件进棚。");
        if (!shortcutSettings.ExportH264 && !shortcutSettings.ExportProRes) return;
        ImGui.SameLine();
        DrawNeed(ffmpegFound, ffmpegFound == false ? "没有 ffmpeg" : "ffmpeg", ffmpegFound == false
            ? "生成视频要用它。没有时会改为导出 EXR。点一下去设置。" : ffmpegNotice.Length > 0 ? ffmpegNotice : "生成视频要用它。");
        if (ImGui.IsItemClicked()) selectSettingsTab = true;
    }

    private static void DrawNeed(bool? fine, string label, string hint)
    {
        float line = ImGui.GetTextLineHeight(), radius = line * 0.24f;
        var at = ImGui.GetCursorScreenPos();
        ImGui.Dummy(new Vector2(radius * 2 + 2, line));
        ImGui.GetWindowDrawList().AddCircleFilled(at + new Vector2(radius + 1, line / 2), radius,
            ImGui.GetColorU32(fine switch { true => Good, false => Attention, _ => new Vector4(0.5f, 0.5f, 0.5f, 1) }));
        ImGui.SameLine(0, 4);
        if (fine == false) ImGui.TextColored(Attention, label); else ImGui.TextDisabled(label);
        if (ImGui.IsItemHovered()) Hint(hint);
    }

    private static void Hint(string text)
    {
        ImGui.BeginTooltip();
        ImGui.PushTextWrapPos(ImGui.GetFontSize() * 28);
        ImGui.TextUnformatted(text);
        ImGui.PopTextWrapPos();
        ImGui.EndTooltip();
    }

    private void DrawRecordPage()
    {
        DrawNeeds();
        if (batch is { Finished: false } queue)
        {
            ImGui.Separator();
            if (OneTakeRunning) { ImGui.TextColored(Heading, "一键录制"); DrawBatchStep(queue, "放弃这次录制"); DrawEnough(); }
            else WrappedPresetText("正在批量录制，进度和停止按钮在「批量录制」标签页。");
            if (batchNotice.Length > 0) WrappedPresetText(batchNotice);
            return;
        }
        if (presetLibrary is not { } library) { WrappedPresetText(presetNotice); return; }
        // Everything but playback is locked during work (S11b): the effect has to be played for it.
        bool busy = IsBusy();
        ImGui.BeginDisabled(busy);
        DrawEffectTools(library);
        DrawEffectList(library);
        if (wantedForm is { } form) { wantedForm = null; OpenPresetForm(form); }
        DrawPresetForm(library);
        ImGui.EndDisabled();
        if (library.LoadWarning.Length != 0) WrappedPresetText(library.LoadWarning);
        if (presetNotice.Length != 0) WrappedPresetText(presetNotice);
        if (pickedPreset is not { } selected) { WrappedPresetText("请在列表里选一个特效。没有的可以用「添加特效」加进来。"); return; }
        ImGui.TextColored(Heading, VisiblePresetLabel(selected.Name));
        if (ImGui.IsItemHovered()) Hint(EffectPaths(selected));
        if (selected.Note.Length > 0) DrawEffectNote(selected);
        DrawPlayback(selected, busy);
        ImGui.Separator();
        DrawOneTakeOffer(selected, busy);
        DrawOneTakeResult(selected);
        ImGui.Spacing();
        // By hand: also what the shortcut and /vfxrec use.
        if (verificationRun != null || genericTrial != null || burstTrial != null) ImGui.SetNextItemOpen(true);
        if (ImGui.CollapsingHeader("手动步骤（自己选要录的部分）###manualSteps")) DrawPresetVerification(selected);
    }

    // An effect that goes on by itself: no need to wait for the longest take.
    private void DrawEnough()
    {
        if (genericTrial is not { Recording: true, Exporting: false } trial) return;
        ImGui.SameLine();
        ImGui.BeginDisabled(trial.SaveRequested);
        if (ImGui.Button("录够了，停止并保存###oneEnough")) trial.SaveRequested = true;
        ImGui.EndDisabled();
    }

    private static string EffectPaths(EffectPreset preset) =>
        preset.Parts is { } parts ? string.Join("\n", parts.Select(p => p.Path).Distinct()) : preset.Path;

    private static void DrawEffectNote(EffectPreset preset)
    {
        int line = preset.Note.IndexOf('\n');
        if (line < 0 && preset.Note.Length <= 80) { WrappedPresetText(preset.Note); return; }
        if (!ImGui.TreeNode("备注###effectNote")) return;
        WrappedPresetText(preset.Note);
        ImGui.TreePop();
    }

    private void DrawEffectTools(PresetLibrary library)
    {
        ImGui.SetNextItemWidth(ImGui.GetFontSize() * 12);
        ImGui.InputTextWithHint("###effectSearch", "搜索全部特效", ref effectSearch, 128);
        ImGui.SameLine();
        ImGui.Checkbox("只看没录过的###effectFresh", ref effectFresh);
        ImGui.SameLine();
        if (ImGui.Button("添加特效…###effectAdd")) ImGui.OpenPopup("###effectAddMenu");
        if (ImGui.BeginPopup("###effectAddMenu"))
        {
            if (ImGui.MenuItem("从副本录像里找")) selectReplayTab = true;
            if (ImGui.MenuItem("输入特效路径…")) wantedForm = PresetAction.Add;
            if (ImGui.MenuItem("导入别人分享的预设…")) ImportPresetPack(library);
            ImGui.EndPopup();
        }
        ImGui.SameLine();
        if (ImGui.Button("管理…###effectManage")) ImGui.OpenPopup("###effectManageMenu");
        if (!ImGui.BeginPopup("###effectManageMenu")) return;
        bool any = pickedPreset != null, own = !effectEverywhere && presetGroup != PresetLibrary.DefaultGroup;
        if (ImGui.MenuItem("编辑选中的特效…", "", false, any)) wantedForm = PresetAction.Edit;
        if (ImGui.MenuItem("移除选中的特效…", "", false, any)) wantedForm = PresetAction.Remove;
        ImGui.Separator();
        if (ImGui.MenuItem("新建分组…")) wantedForm = PresetAction.AddGroup;
        if (ImGui.MenuItem("重命名当前分组…", "", false, own)) wantedForm = PresetAction.RenameGroup;
        if (ImGui.MenuItem("删除当前分组…", "", false, own)) wantedForm = PresetAction.RemoveGroup;
        ImGui.Separator();
        if (ImGui.MenuItem("导出选中的特效…", "", false, any) && pickedPreset is { } item) ExportPresetPack(library, [item.Path], [], "vfx-preset");
        if (ImGui.MenuItem("导出当前分组…", "", false, !effectEverywhere))
            ExportPresetPack(library, library.Presets.Where(p => p.Group == presetGroup).Select(p => p.Path).ToArray(), [presetGroup], "vfx-preset-group");
        if (ImGui.MenuItem("导出整个预设库…"))
            ExportPresetPack(library, library.Presets.Select(p => p.Path).ToArray(), library.Groups.ToArray(), "vfx-presets");
        ImGui.EndPopup();
    }

    private void DrawEffectList(PresetLibrary library)
    {
        float height = ImGui.GetTextLineHeightWithSpacing() * 11;
        if (ImGui.BeginChild("##effectGroups", new Vector2(ImGui.GetFontSize() * 12, height), true, ImGuiWindowFlags.None))
        {
            if (ImGui.BeginTable("##groupTable", 2, ImGuiTableFlags.SizingFixedFit))
            {
                ImGui.TableSetupColumn("group", ImGuiTableColumnFlags.WidthStretch);
                ImGui.TableSetupColumn("count");
                if (DrawGroupRow("全部", library.Presets.Count, -1, effectEverywhere)) effectEverywhere = true;
                for (int index = 0; index < library.Groups.Count; index++)
                {
                    string group = library.Groups[index];
                    if (!DrawGroupRow(group, library.Presets.Count(p => p.Group == group), index, !effectEverywhere && group == presetGroup)) continue;
                    effectEverywhere = false;
                    effectSearch = "";
                    if (group != presetGroup) PickPreset(library, group, library.Presets.FirstOrDefault(p => p.Group == group));
                }
                ImGui.EndTable();
            }
        }
        ImGui.EndChild();
        ImGui.SameLine();
        if (ImGui.BeginChild("##effects", new Vector2(-1, height), true, ImGuiWindowFlags.None))
        {
            string search = effectSearch.Trim();
            // A search goes through every group: nobody remembers where an effect was put.
            var shown = library.Presets.Where(p => (effectEverywhere || search.Length > 0 || p.Group == presetGroup) &&
                EffectSearch.Matches(p, search) && (!effectFresh || !IsRecorded(p))).ToArray();
            if (shown.Length == 0) ImGui.TextDisabled(search.Length > 0 ? "没有找到" : effectFresh ? "这里的都录过了" : "此分组尚无特效");
            else if (ImGui.BeginTable("##effectTable", 2, ImGuiTableFlags.SizingFixedFit))
            {
                ImGui.TableSetupColumn("name", ImGuiTableColumnFlags.WidthStretch);
                ImGui.TableSetupColumn("state");
                foreach (var preset in shown) DrawEffectRow(library, preset);
                ImGui.EndTable();
            }
        }
        ImGui.EndChild();
    }

    private static bool DrawGroupRow(string group, int count, int index, bool current)
    {
        ImGui.PushID(index);
        ImGui.TableNextRow();
        ImGui.TableNextColumn();
        bool picked = ImGui.Selectable(VisiblePresetLabel(group) + "###group", current, ImGuiSelectableFlags.SpanAllColumns);
        if (ImGui.IsItemHovered()) Hint(group);
        ImGui.TableNextColumn();
        ImGui.TextDisabled(count.ToString());
        ImGui.PopID();
        return picked;
    }

    private void DrawEffectRow(PresetLibrary library, EffectPreset preset)
    {
        ImGui.PushID(preset.Path);
        ImGui.TableNextRow();
        ImGui.TableNextColumn();
        bool current = preset.Path == pickedPreset?.Path;
        if (ImGui.Selectable(VisiblePresetLabel(preset.Name) + "###effect", current, ImGuiSelectableFlags.SpanAllColumns)) PickPreset(library, preset.Group, preset);
        if (current && ImGui.IsWindowAppearing()) ImGui.SetScrollHereY();
        if (ImGui.IsItemHovered()) Hint($"{(preset.Note.Length > 0 ? preset.Note + "\n" : "")}分组：{preset.Group}\n{EffectPaths(preset)}");
        ImGui.TableNextColumn();
        if (IsRecorded(preset)) ImGui.TextColored(Good, "已录");
        else if (previewCameras?.Of(preset.Path) != null) ImGui.TextDisabled("有机位");
        ImGui.PopID();
    }

    // Asked for every effect of the list in every frame: the name of its takes is worked out once.
    private readonly Dictionary<string, string> takeNames = [];

    private bool IsRecorded(EffectPreset preset)
    {
        if (!takeNames.TryGetValue(preset.Name, out var name)) takeNames[preset.Name] = name = RecordingLabel.Clean(preset.Name, RecordingLabel.MaxEffect, "特效");
        return RecordedNames(preset.Group).Contains(name);
    }

    private void DrawOneTakeOffer(EffectPreset preset, bool busy)
    {
        ImGui.SetNextItemWidth(ImGui.GetFontSize() * 12);
        DrawSeconds("最长秒数###oneSeconds");
        DrawExportSummary();
        if (MemoryWarning() is { } memory) WrappedPresetText(memory);
        DrawLabWarning();
        string? problem = BatchProblem(preset) is { } reason ? reason + (SpawnFor(preset) is PresetSpawn.Link or PresetSpawn.Target ? "：用下面的「手动步骤」。" : "。")
            : editorSeen && playError != null ? playError : captureProblem ?? (!client.IsLoggedIn ? "登录角色后即可录制。" : busy ? "请等当前操作结束。" : null);
        ImGui.BeginDisabled(problem != null || !CanPlay || !CanBegin() || batchAction != null);
        ImGui.PushStyleColor(ImGuiCol.Button, new Vector4(0.16f, 0.42f, 0.66f, 1));
        ImGui.PushStyleColor(ImGuiCol.ButtonHovered, new Vector4(0.2f, 0.5f, 0.78f, 1));
        ImGui.PushStyleColor(ImGuiCol.ButtonActive, new Vector4(0.13f, 0.36f, 0.58f, 1));
        if (ImGui.Button("一键录制###oneTake", new Vector2(ImGui.GetFontSize() * 9, ImGui.GetFrameHeight() * 1.4f))) batchAction = () => StartOneTake(preset, false);
        ImGui.PopStyleColor(3);
        ImGui.EndDisabled();
        if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
            Hint("用现在的镜头，自动验证、播放、录制并导出。开始后不要动镜头和角色，提示可以动了再动。");
        if (previewCameras?.Of(preset.Path) != null)
        {
            ImGui.SameLine();
            ImGui.BeginDisabled(problem != null || !CanPlay || !CanBegin() || batchAction != null);
            if (ImGui.Button("用记下的机位录###oneTakeView", new Vector2(0, ImGui.GetFrameHeight() * 1.4f))) batchAction = () => StartOneTake(preset, true);
            ImGui.EndDisabled();
            if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled)) Hint("先把镜头摆回上次播放这个特效时的位置，录完再放回来。");
        }
        if (problem != null) WrappedPresetText(problem);
        else ImGui.TextDisabled("自动验证 → 播放 → 录制 → 导出");
        if (batchNotice.Length > 0) WrappedPresetText(batchNotice);
    }

    // Framework thread.
    private void StartOneTake(EffectPreset preset, bool ownView)
    {
        var before = batch;
        StartBatch([preset], ownView);
        (batchBefore, oneTake) = (before, batch);
    }

    private void DrawOneTakeResult(EffectPreset preset)
    {
        if (oneTake is not { Finished: true } queue || queue.Items[0] is not { } item || item.Path != preset.Path) return;
        ImGui.PushID("oneTake");
        ImGui.Separator();
        if (item.Status == BatchStatus.Done)
        {
            ImGui.TextColored(Good, "录好了。请看一眼预览图，确认没有混进别的东西。");
            if (item.Note.Length > 0) WrappedPresetText("请留意：" + item.Note + "。");
            if (genericOutput is { } output && output.Folder == item.Folder) DrawOutput(output);
            else if (item.Folder is { } folder && ImGui.SmallButton("在素材库中查看")) ShowInLibrary(folder);
        }
        else
        {
            ImGui.TextColored(Attention, "这次没有录成。");
            if (item.Note.Length > 0) WrappedPresetText(item.Note);
        }
        ImGui.PopID();
    }

    private void DrawExportSummary()
    {
        var parts = ChosenFormats().Select(GenericSequence.FormatName).ToList();
        if (shortcutSettings.ExportPreview) parts.Add("预览图");
        if (shortcutSettings.ExportSound) parts.Add("音效");
        ImGui.TextDisabled("导出：" + string.Join("、", parts));
        ImGui.SameLine();
        if (ImGui.SmallButton("修改###exportSettings")) selectSettingsTab = true;
    }

    private void DrawSettings()
    {
        ImGui.TextColored(Heading, "录制");
        ImGui.SetNextItemWidth(ImGui.GetFontSize() * 12);
        DrawSeconds("最长秒数###settingSeconds");
        DrawPlayOnRecord();
        DrawPlayer();
        ImGui.Separator();
        ImGui.TextColored(Heading, "保存位置");
        DrawPlaces();
        ImGui.Separator();
        ImGui.TextColored(Heading, "导出");
        DrawExportOptions();
        ImGui.Separator();
        ImGui.TextColored(Heading, "快捷键与命令");
        DrawShortcutSettings();
        ImGui.Separator();
        if (!ImGui.TreeNode("诊断和旧功能（平时不用动）###settingDiagnostics")) return;
        if (DrawReferenceOptions()) pi.SavePluginConfig(shortcutSettings);
        bool pixel = shortcutSettings.PixelChecks;
        if (ImGui.Checkbox("验证时做单笔像素检查、冻结与模板诊断（较慢，旧诊断）", ref pixel))
        {
            shortcutSettings.PixelChecks = pixel;
            pi.SavePluginConfig(shortcutSettings);
        }
        bool legacyRecorder = shortcutSettings.ShowLegacyRecorder;
        if (ImGui.Checkbox("在「录制」页显示旧的专用录制（蓝扇 / 分摊塔）", ref legacyRecorder))
        {
            shortcutSettings.ShowLegacyRecorder = legacyRecorder;
            pi.SavePluginConfig(shortcutSettings);
        }
        if (legacyRecorder)
            WrappedPresetText("旧流程不用验证，分摊塔最长可录 15 秒，但只录预先登记的绘制，蓝扇会缺扇尖的光晕。");
        ImGui.TreePop();
    }
}
