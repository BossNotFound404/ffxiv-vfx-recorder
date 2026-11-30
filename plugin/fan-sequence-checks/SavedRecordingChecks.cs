using System.Text.Json;
using VfxRecorder;

internal static class SavedRecordingChecks
{
    internal static void Run(string directory)
    {
        string path = Path.Combine(directory, "已归档的录制.json");
        var header = new Dictionary<string, object>
        {
            ["schema"] = "fan-native-operation-sequence-v2", ["captureExtent"] = "full_target",
            ["samplingMode"] = "paced_qpc", ["hostExecutable"] = "ffxiv_dx11.exe",
            ["processId"] = 123, ["sessionShot"] = 4, ["requestToken"] = new string('a', 32),
            ["status"] = "complete", ["requestedFrames"] = 2, ["observedFrames"] = 2,
            ["faultPresent"] = 0, ["frames"] = new[] { new { index = 0 }, new { index = 1 } },
        };
        void Save() => File.WriteAllText(path, JsonSerializer.Serialize(header));
        void ExpectInvalid()
        {
            try { SavedRecording.Open(path); }
            catch (InvalidDataException) { return; }
            throw new InvalidOperationException("应拒绝无效的原始索引。");
        }
        Save();
        var fan = SavedRecording.Open(path).Fan;
        if (fan is not { CanExport: true } || fan.Request.RequestedFrames != 2 || !fan.Request.Paced60)
            throw new InvalidOperationException("归档的全画幅蓝扇未识别。");
        header["schema"] = "fan-native-sequence-v1";
        header["status"] = "fan_draw_budget_exhausted";
        Save();
        if (SavedRecording.Open(path).Fan is not { CanExport: true, Request.Paced60: false })
            throw new InvalidOperationException("归档的早期蓝扇未识别。");
        header["schema"] = "tower-native-operation-sequence-v1";
        header["asset"] = "vfx/omen/eff/m0119_trap_01t.avfx";
        header["assetSha256"] = "84cac894154232a3c63c39282341160de63c130126919c25a178eb59038cbfc5";
        header["assetIdentification"] = "isolated_selected_preview_with_ordered_draw_signatures";
        header["status"] = "complete";
        var names = Enumerable.Range(0, 2).Select(i => $"{Path.GetFileName(path)}.frame-{i}.fanop").ToArray();
        header["frames"] = names.Select((name, i) => new { index = i, file = name, bytes = 1 }).ToArray();
        foreach (string name in names) File.WriteAllBytes(Path.Combine(directory, name), [0]);
        Save();
        if (SavedRecording.Open(path).Tower is not { CanExport: true, FrameCount: 2 })
            throw new InvalidOperationException("归档的分摊塔未识别。");
        File.Delete(Path.Combine(directory, names[1]));
        ExpectInvalid();
        header["schema"] = "fan-paced-operation-export-v2";
        Save();
        ExpectInvalid();
        header["schema"] = "fan-native-sequence-v1";
        header["requestToken"] = "invalid";
        Save();
        ExpectInvalid();
    }
}
