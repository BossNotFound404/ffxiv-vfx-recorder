using System.Text.Json.Nodes;
using RoundTableStudio;
using VfxRecorder;

// 0.5.0-dev: generic key collection from a same-session preset comparison
// and validation of a native generic index.
internal static class GenericSequenceChecks
{
    internal static void Run(string directory)
    {
        string folder = Path.Combine(directory, "generic");
        Directory.CreateDirectory(folder);
        var session = new FanProbeSession(4242, new DateTime(2026, 11, 29, 0, 0, 0, DateTimeKind.Utc), folder);
        const string crack = "a95daf1c807759db", smoke = "70c618d71f22a3ab", relight = "1111111111111111",
            scenery = "2222222222222222", ambient = "3333333333333333", once = "4444444444444444";
        JsonObject Row(int sequence, int count, bool blend, int mask, string? key) => new()
        {
            ["type"] = "draw_indexed", ["sequence"] = sequence, ["drawOrdinal"] = sequence, ["elementCount"] = count,
            ["blendEnabled"] = blend, ["srcBlend"] = blend ? 5 : 2, ["dstBlend"] = blend ? 6 : 1, ["blendOp"] = 1,
            ["writeMask"] = mask, ["genericDrawKey"] = key,
        };
        void Report(int shot, params JsonObject[] rows) => File.WriteAllText(
            Path.Combine(folder, session.Stem + (shot == 1 ? "" : $"-shot-{shot}") + ".json"),
            new JsonObject { ["hostExecutable"] = FanProbeSession.Host, ["processId"] = session.ProcessId,
                ["sessionShot"] = shot, ["events"] = new JsonArray(rows) }.ToJsonString());
        // Empty samples: ambient effects are present without the target.
        Report(2, Row(10, 6, true, 15, ambient));
        Report(3, Row(10, 6, true, 15, ambient));
        // Changed samples: the crack, smoke with a varying element count, an
        // effect-light relit pass, opaque scenery, and a one-off blended draw.
        Report(5, Row(10, 6, true, 15, ambient), Row(132, 240, true, 15, crack), Row(150, 12, true, 15, smoke),
            Row(160, 786, true, 7, relight), Row(161, 4347, false, 15, scenery), Row(170, 18, true, 15, once));
        Report(6, Row(132, 240, true, 15, crack), Row(150, 30, true, 15, smoke), Row(160, 786, true, 7, relight),
            Row(161, 4347, false, 15, scenery));
        Report(7, Row(160, 786, true, 7, relight), Row(161, 4347, false, 15, scenery), Row(171, 72, true, 15, smoke));
        Report(8, Row(132, 240, true, 15, crack));   // a playing sample without visible change is ignored
        string comparison = Path.Combine(folder, "comparison.json");
        JsonObject Sample(int shot, bool visible) => new() { ["shotNumber"] = shot, ["visibleChange"] = visible };
        void Comparison(string stem) => File.WriteAllText(comparison, new JsonObject
        {
            ["session"] = stem,
            ["empty"] = new JsonArray(Sample(2, false), Sample(3, false)),
            ["playing"] = new JsonArray(Sample(5, true), Sample(6, true), Sample(7, true), Sample(8, false)),
        }.ToJsonString());

        Comparison(session.Stem);
        var plan = GenericSequence.Collect(comparison, session);
        var listed = plan.Keys.Select(k => k.Key).ToHashSet();
        Require(!listed.Contains(ambient), "空场出现过的标识不应成为候选。");
        Require(listed.SetEquals([crack, smoke, relight, scenery, once]), "播放变化帧里空场没有的标识都应列出。");
        Require(plan.Defaults().ToHashSet().SetEquals([crack, smoke, once]), "默认勾选所有完整混合绘制（含只出现一次的短暂部分）。");
        var smokeInfo = plan.Keys.Single(k => k.Key == smoke);
        Require(smokeInfo.Shots == 3 && smokeInfo.Label.Contains("12/30/72"), "逐帧变化的粒子数应归到同一标识。");
        Require(plan.Keys.Single(k => k.Key == crack).Shots == 3, "中心画面无明显变化的播放样本也应计入（大范围特效可能超出中心区域）。");
        Require(plan.Keys.Single(k => k.Key == once).Label.Contains("仅 1 张"), "只出现一次的候选应有提示。");
        Require(plan.Keys.Take(3).All(k => k.Default), "默认勾选的标识应排在前面。");

        Comparison("draws-1-1");
        Expect(() => GenericSequence.Collect(comparison, session), "另一次游戏启动");

        // Native index validation.
        string index = Path.Combine(folder, session.Stem + "-shot-20.json");
        var request = new FanSequenceRequest(session, 20, new string('a', 32), index, Paced60: true, RequestedFrames: 4, ManualStop: true);
        JsonObject Index(string status, params string[] keys) => new()
        {
            ["schema"] = "generic-native-operation-sequence-v1", ["status"] = status, ["requestToken"] = request.Token,
            ["hostExecutable"] = FanProbeSession.Host, ["processId"] = session.ProcessId, ["sessionShot"] = 20,
            ["requestedFrames"] = 4, ["samplingMode"] = FanSequenceBridge.PacedSamplingMode, ["captureExtent"] = "full_target",
            ["genericKeys"] = new JsonArray(keys.Select(k => (JsonNode)k).ToArray()), ["stopReason"] = "user",
            ["frames"] = new JsonArray(
                new JsonObject { ["index"] = 0, ["affineMismatch"] = false },
                new JsonObject { ["index"] = 1, ["affineMismatch"] = true }),
        };
        File.WriteAllText(index, Index("complete", crack, smoke).ToJsonString());
        var take = GenericSequence.ReadCompleted(request, [crack, smoke], 4);
        Require(take.Frames == 2 && take.AffineMismatchFrames.SequenceEqual([1]) && take.StopReason == "user", "通用索引解析错误。");
        Expect(() => GenericSequence.ReadCompleted(request, [smoke, crack], 4), "标识");
        File.WriteAllText(index, Index("generic_unsupported_min_max_blend", crack).ToJsonString());
        Expect(() => GenericSequence.ReadCompleted(request, [crack], 4), "generic_unsupported_min_max_blend");

        // 0.6 export options are passed to FanExport verbatim.
        string[] Args(GenericSequence.ExportOptions o) => GenericSequence.ExportArguments(take, "OUT", o).ToArray();
        var defaults = Args(new());
        Require(defaults.SequenceEqual(["--index", index, "--out", "OUT", "--paced-operations", "--exr-precision", "half",
            "--no-crop", "--formats", "h264", "--after-export", "pack", "--progress", index + ".progress.json"]), "0.7 默认导出参数错误。");
        // 0.7: formats keep a fixed order, the ffmpeg path is passed only when set.
        var all = Args(new(Formats: ["prores", "h264", "exr"], Ffmpeg: " D:\\ff\\ffmpeg.exe "));
        Require(all.SkipWhile(a => a != "--formats").Skip(1).First() == "exr,h264,prores" &&
            all.SkipWhile(a => a != "--ffmpeg").Skip(1).First() == "D:\\ff\\ffmpeg.exe", "格式或 ffmpeg 参数错误。");
        Require(!Args(new(Ffmpeg: "  ")).Contains("--ffmpeg") && Args(new(Formats: [])).Contains("h264"), "空 ffmpeg 或空格式处理错误。");
        var entry = new GenericSequence.ExportEntry(folder, "x-generic-AE", index, 2, ["exr"], "packed");
        var re = GenericSequence.ReexportArguments(entry, ["prores", "h264"], false, null, true).ToArray();
        Require(re.SequenceEqual(["--index", index, "--add-formats", folder, "--formats", "h264,prores", "--exr-precision", "full",
            "--overwrite", "--progress", Path.Combine(folder, "reexport.progress.json")]), "重新导出参数错误。");
        Require(!new GenericSequence.ExportEntry(folder, "x", index, 2, [], "deleted").CanExport, "已删除原始数据不应可导出。");
        using (var m = System.Text.Json.JsonDocument.Parse("{\"formats\":[\"h264\",\"bogus\",\"exr\"]}"))
            Require(GenericSequence.Formats(m.RootElement).SequenceEqual(["h264", "exr"]), "格式列表解析错误。");
        using (var m = System.Text.Json.JsonDocument.Parse("{}"))
            Require(GenericSequence.Formats(m.RootElement).SequenceEqual(["exr"]), "旧导出应视为 EXR。");
        var legacy = Args(new(false, false, true, GenericSequence.AfterExport.Keep));
        Require(legacy.Contains("full") && legacy.Contains("--no-crop") && legacy.Contains("--coverage") && legacy.Contains("keep"),
            "0.5.2 兼容导出参数错误。");
        Require(Args(new(Raw: GenericSequence.AfterExport.Delete)).Contains("delete"), "删除原始数据参数错误。");

        // Progress file and the raw-data note shown after export.
        string progress = Path.Combine(folder, "p.json");
        File.WriteAllText(progress, "{\"phase\":\"compress\",\"done\":3,\"total\":8}");
        Require(GenericSequence.ReadProgress(progress) == new GenericSequence.Progress("compress", 3, 8), "进度文件解析错误。");
        File.WriteAllText(progress, "{\"phase\":");
        Require(GenericSequence.ReadProgress(progress) == null && GenericSequence.ReadProgress(progress + ".none") == null,
            "损坏或缺失的进度文件应被忽略。");
        string Note(string json) { using var d = System.Text.Json.JsonDocument.Parse(json); return GenericSequence.RawNote(d.RootElement); }
        Require(Note("{}").Contains("未压缩"), "无压缩记录时的说明错误。");
        Require(Note("{\"rawArchive\":{\"rawBytes\":4294967296,\"archiveBytes\":1288490188}}").Contains("4.00 GB → 1.20 GB"),
            "压缩结果说明错误。");
        Require(Note("{\"rawArchive\":{\"error\":\"disk\"}}").Contains("原文件保持不变"), "压缩失败说明错误。");
        Require(Note("{\"rawArchive\":{\"deleted\":true,\"freedBytes\":1048576}}").Contains("无法再重新导出"), "删除说明错误。");
    }

    private static void Expect(Action action, string fragment)
    {
        try { action(); }
        catch (InvalidDataException e) when (e.Message.Contains(fragment)) { return; }
        throw new InvalidOperationException($"应拒绝并提示「{fragment}」。");
    }

    private static void Require(bool pass, string message)
    {
        if (!pass) throw new InvalidOperationException(message);
    }
}
