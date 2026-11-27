using System.Text.Json.Nodes;
using VfxRecorder;

internal static class PresetLibraryChecks
{
    internal static void Run(string directory)
    {
        const string group = "第一阶段", emptyGroup = "备用", path = "vfx/omen/eff/test.avfx";
        var source = new PresetLibrary(Path.Combine(directory, "本机预设"));
        source.AddGroup(group);
        source.AddGroup(emptyGroup);
        source.SavePreset(PresetLibrary.FanPath, "对方的蓝扇", "", group);
        source.SavePreset(path, "地面提示", "第一次出现\n靠近边缘", group, select: true);

        string file = Path.Combine(directory, "分享预设.json");
        source.ExportFile(file, [PresetLibrary.FanPath, path], [group, emptyGroup]);
        var pack = JsonNode.Parse(File.ReadAllText(file))!.AsObject();
        var entries = pack["presets"]!.AsArray();
        var custom = entries.Single(p => (string?)p!["path"] == path)!;
        Require(!pack.ContainsKey("selectedPath") && custom.AsObject().Count == 4, "分享包只能包含预设元数据。");
        custom["captureKind"] = "Tower";
        var duplicate = custom.DeepClone();
        duplicate["path"] = path.ToUpperInvariant().Replace('/', '\\');
        duplicate["name"] = "同一路径的另一名称";
        entries.Add(duplicate);
        File.WriteAllText(file, pack.ToJsonString());

        string receiverDirectory = Path.Combine(directory, "接收方预设");
        var receiver = new PresetLibrary(receiverDirectory);
        receiver.SavePreset(PresetLibrary.FanPath, "我的蓝扇", "本地备注", PresetLibrary.DefaultGroup);
        receiver.Select(PresetLibrary.TowerPath);
        receiver.ImportFile(file);
        receiver.ImportFile(file);
        Require(receiver.SelectedPath == PresetLibrary.TowerPath && receiver.Groups.Contains(emptyGroup),
            "导入应保留原有选择并带入空分组。");
        Require(receiver.Presets.Count == 3 && receiver.Presets.Single(p => p.Path == PresetLibrary.FanPath) ==
            new EffectPreset(PresetLibrary.FanPath, "我的蓝扇", "本地备注", PresetLibrary.DefaultGroup),
            "按标准化路径去重时应保留本地自定义内容。");
        var added = receiver.Presets.Single(p => p.Path == path);
        Require(added == new EffectPreset(path, "地面提示", "第一次出现\n靠近边缘", group) &&
            added.CaptureKind == PresetCaptureKind.Unverified, "分享包不能改变未知路径的录制能力。");

        receiver.Select(path);
        receiver.RenameGroup(group, "重命名");
        var reloaded = new PresetLibrary(receiverDirectory);
        Require(reloaded.SelectedPath == path && reloaded.Groups.Contains(emptyGroup) &&
            reloaded.Presets.Single(p => p.Path == path).Group == "重命名", "重载后应保留选择、备注和分组。");
        reloaded.DeleteGroup("重命名");
        var afterDelete = new PresetLibrary(receiverDirectory);
        Require(!afterDelete.Groups.Contains("重命名") && afterDelete.Presets.Single(p => p.Path == path) ==
            (added with { Group = PresetLibrary.DefaultGroup }), "删除分组后原预设应保存在未分组。");

        string previous = File.ReadAllText(file);
        try { source.ExportFile(file, [path]); }
        catch (IOException) when (File.ReadAllText(file) == previous) { return; }
        throw new InvalidOperationException("另存的分享包不应覆盖已有文件。");
    }

    private static void Require(bool pass, string message)
    {
        if (!pass) throw new InvalidOperationException(message);
    }
}
