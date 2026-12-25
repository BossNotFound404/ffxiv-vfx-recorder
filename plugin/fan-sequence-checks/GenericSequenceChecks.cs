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

        // R3b: a lamp of the effect is blended with a full mask, but goes to the two light buffers.
        const string lamp = "5555555555555555";
        JsonObject Lit(JsonObject row, int targets)
        {
            row["identity"] = new JsonObject { ["renderTargets"] = new JsonArray(Enumerable.Range(0, targets).Select(i => (JsonNode)new JsonObject { ["slot"] = i }).ToArray()) };
            return row;
        }
        Require(plan.LightNotice == null, "没有灯光时不应提示。");
        Report(9, Lit(Row(132, 240, true, 15, crack), 1), Lit(Row(140, 768, true, 15, lamp), 2));
        File.WriteAllText(comparison, new JsonObject { ["session"] = session.Stem, ["empty"] = new JsonArray(Sample(2, false)), ["playing"] = new JsonArray(Sample(9, true)) }.ToJsonString());
        plan = GenericSequence.Collect(comparison, session);
        Require(plan.Defaults().SequenceEqual([crack]) && plan.Keys.Single(k => k.Key == lamp) is { Light: true, Default: false } && plan.LightNotice!.Contains("1 组"),
            "特效的灯光不能录，应排除并说明。");
        File.WriteAllText(comparison, new JsonObject { ["session"] = session.Stem, ["empty"] = new JsonArray(Sample(2, false)), ["playing"] = new JsonArray(Sample(3, false)) }.ToJsonString());
        void NotShown(string what)
        {
            try { GenericSequence.Collect(comparison, session); }
            catch (GenericSequence.NotShownException error) when (error.Message.Contains("没有显示出来")) { return; }
            throw new InvalidOperationException(what);
        }
        NotShown("没有新绘制时应报没有显示。");

        // R3g: a window of the game that opens meanwhile goes into the finished 8-bit picture (87) and is no effect.
        JsonObject Into(JsonObject row, int format)
        {
            row["identity"] = new JsonObject { ["renderTargets"] = new JsonArray(new JsonObject { ["slot"] = 0, ["viewFormat"] = format }) };
            return row;
        }
        void Playing(int shot) => File.WriteAllText(comparison, new JsonObject { ["session"] = session.Stem, ["empty"] = new JsonArray(Sample(2, false)), ["playing"] = new JsonArray(Sample(shot, true)) }.ToJsonString());
        Report(10, Into(Row(150, 6, true, 15, lamp), 87));
        Playing(10);
        NotShown("只有界面时应报没有显示。");
        foreach (int format in new[] { 2, 10, 26 })
        {
            Report(11, Into(Row(150, 6, true, 15, lamp), 87), Into(Row(132, 240, true, 15, crack), format));
            Playing(11);
            Require(GenericSequence.Collect(comparison, session).Keys.Select(k => k.Key).SequenceEqual([crack]), "界面不应成为候选，特效应保留：" + format);
        }
        Require(GenericSequence.MemoryFull(223, 240) is var full && full.Contains("223") && full.Contains("3.5 秒") && !GenericSequence.MemoryFull(40, 240).Contains("秒数"), "内存用满的说明错误：" + full);

        string framed = Path.Combine(folder, "framed.png");
        // The edge is what the export found in every frame, whatever the size of the brightest one.
        foreach (var (w, h, cut, note) in new[] { (1374, 1440, 0, null), (1374, 1440, 6, "有 6 帧碰到了画面边缘"), (900, 200, 1, "有 1 帧碰到了画面边缘"), (140, 141, 0, "很小"), (900, 200, 0, null), (1239, 608, 0, null) })
        {
            File.WriteAllText(Path.Combine(folder, "sequence.json"), $$"""{"width":2560,"height":1440,"edge":{"visibleFrames":{{cut}},"strongest":0.5} }""");
            byte[] png = [137, 80, 78, 71, 13, 10, 26, 10, 0, 0, 0, 13, 73, 72, 68, 82, 0, 0, (byte)(w >> 8), (byte)w, 0, 0, (byte)(h >> 8), (byte)h];
            File.WriteAllBytes(framed, png);
            string? said = GenericSequence.FramingNote(folder, framed);
            Require(note == null ? said == null : said?.Contains(note) == true, $"{w}×{h} 的提示错误：{said}");
        }
        Require(GenericSequence.FramingNote(folder, null) == null && GenericSequence.FramingNote(folder, framed + ".none") == null, "没有预览图时不应报错。");
        File.WriteAllText(Path.Combine(folder, "sequence.json"), """{"width":2560,"height":1440,"edge":{"visibleFrames":3,"strongest":0.5}}""");
        Require(GenericSequence.FramingNote(folder, null)?.Contains("有 3 帧") == true, "没有预览图也应提示碰到边缘。");
        File.WriteAllText(Path.Combine(folder, "sequence.json"), """{"width":2560,"height":1440}""");
        Require(GenericSequence.FramingNote(folder, framed) == null, "旧记录没有逐帧结果时不应提示。");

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
        // R3h: a take without the effect is told apart before anything is exported.
        GenericSequence.RequireShown(take with { DrawnFrames = 1 });
        try { GenericSequence.RequireShown(take with { DrawnFrames = 0 }); throw new InvalidOperationException("空录制应报没有显示。"); }
        catch (GenericSequence.NotShownException error) when (error.Message.Contains("2 帧")) { }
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
        // What the capture folder takes, and what cleaning it did.
        var space = GenericSequence.ReadSpace("{\"schema\":\"vfx-recorder-space-v1\",\"verification\":{\"count\":2,\"bytes\":5}," +
            "\"diagnostics\":{\"count\":3,\"bytes\":5368709120},\"archives\":{\"count\":4,\"bytes\":7},\"loose\":{\"count\":0,\"bytes\":0},\"unreadable\":1}");
        Require(space == new GenericSequence.Space(new(2, 5), new(3, 5368709120), new(4, 7), new(0, 0), 1), "占用情况解析错误。");
        string cleaned = GenericSequence.CleanText("{\"freedBytes\":1288490188,\"verification\":0,\"diagnostics\":3,\"failed\":1}");
        Require(cleaned.Contains("1.20 GB") && !cleaned.Contains("单帧") && cleaned.Contains("3 次录制") && cleaned.Contains("1 项没有清理"), "清理结果说明错误。");

        ManyCandidates(directory);
        ExportListStates();
        ReferenceRequestFlag();
        Stills(directory);
        Loops(directory);
        Labels(directory, take);
    }

    // S9: names, the library folder and the preview picture.
    private static void Labels(string directory, GenericSequence.Take take)
    {
        string C(string text, int limit = 24) => RecordingLabel.Clean(text, limit, "空");
        Require(C("绝命战士-蓝扇形") == "绝命战士-蓝扇形" && C(" 塔/50%: a?  b. ") == "塔／50％： a？ b", "名称清理错误。");
        Require(C("a\nb\u2028c\ue03cd") == "a b c d" && C("...") == "空" && C("") == "空" && C(null!) == "空", "不可见字符处理错误。");
        Require(C("con") == "_con" && C("COM1.x") == "_COM1.x" && C("console") == "console", "系统保留名处理错误。");
        Require(C(new string('塔', 30)).Length == 24 && C("abc🔥", 4) == "abc" && C("abc🔥", 5) == "abc🔥", "截短不应拆开字符。");

        string root = Path.Combine(directory, "labels");
        Directory.CreateDirectory(root);
        var preset = new EffectPreset("vfx/a.avfx", "蓝扇/形", "", "绝伊甸");
        var when = new DateTimeOffset(2026, 12, 16, 0, 29, 40, TimeSpan.FromHours(9));
        var first = RecordingLabel.Create(root, preset, "2026.11.25", when);
        Require(first.Name == "蓝扇／形_20261216-0029" && first.ExportFolder ==
            Path.Combine(root, "绝伊甸", "蓝扇／形_20261216-0029"), "素材名或目录错误。");
        Directory.CreateDirectory(first.ExportFolder);
        Require(RecordingLabel.Create(root, preset, "", when).Name == first.Name + "-2", "同一分钟的重名应编号。");
        string index = Path.Combine(root, "draws-1-2.json");
        first.Write(index, "older");
        first.Write(index, "token");   // replaces an orphan of the same request file
        Require(!File.Exists(index + ".label.json.tmp"), "素材信息的临时文件没有清理。");
        using (var saved = System.Text.Json.JsonDocument.Parse(File.ReadAllBytes(index + ".label.json")))
        {
            var r = saved.RootElement;
            Require(r.GetProperty("schema").GetString() == "recording-label/1" && r.GetProperty("name").GetString() == first.Name &&
                r.GetProperty("requestToken").GetString() == "token" && r.GetProperty("preset").GetProperty("name").GetString() == "蓝扇/形",
                "素材信息文件错误。");
        }
        Require(GenericSequence.OutputPath(take).EndsWith("-generic-AE", StringComparison.Ordinal) &&
            GenericSequence.OutputPath(take with { Label = first }) == first.ExportFolder, "导出位置错误。");
        Library(directory);
        Require(GenericSequence.ExportArguments(take, "OUT", new(Preview: true)).Contains("--preview"), "预览图参数错误。");

        File.WriteAllText(Path.Combine(root, "x_预览.png"), "png");
        string? Preview(string json) { using var d = System.Text.Json.JsonDocument.Parse(json); return GenericSequence.PreviewFile(d.RootElement, root); }
        Require(Preview("{\"preview\":{\"file\":\"x_预览.png\"}}") == Path.Combine(root, "x_预览.png") && Preview("{}") == null &&
            Preview("{\"preview\":{\"file\":\"../x_预览.png\"}}") == null && Preview("{\"preview\":{\"file\":\"y_预览.png\"}}") == null, "预览图路径检查错误。");
        Require(GenericSequence.StillArguments("a.json", "out", 7, "dark", 0, preview: true).SequenceEqual(
            ["--index", "a.json", "--still", "out", "--still-frame", "7", "--still-backing", "dark", "--still-preview"]), "更换预览图参数错误。");
        string line = System.Text.Json.JsonSerializer.Serialize(new
        {
            file = Path.Combine(root, "x_预览.png"), frame = 7, width = 3, height = 2, backing = "dark", meanError = 0.4, p99Error = 2.0,
        });
        Require(GenericSequence.ReadStill(line, root, 7, "dark", preview: true).Summary.Contains("新的预览图"), "更换预览图结果错误。");
        Expect(() => GenericSequence.ReadStill(line, root, 7, "dark"), "导出目录");
    }

    // The library's place, what is recorded more than once, and what deleting reports.
    private static void Library(string directory)
    {
        string captures = Path.Combine(directory, "captures"), chosen = Path.Combine(directory, "chosen", "deep");
        Require(RecordingLabel.LibraryFolder(captures, "") == Path.Combine(captures, "素材库") && RecordingLabel.LibraryFolder(captures, chosen) == chosen, "素材库位置错误。");
        Require(RecordingLabel.LibraryProblem(@"D:\素材", captures) == null && RecordingLabel.LibraryProblem(Path.Combine(captures, "素材库"), captures) == null, "能用的位置被拒绝了。");
        foreach (string bad in new[] { @"D:\", "D:", "素材", @"\\nas\x", @"D:\50%", @"D:\" + new string('a', 130), captures, captures.ToUpperInvariant() + "\\" })
            Require(RecordingLabel.LibraryProblem(bad, captures) != null, "不能用的位置没有被拒绝：" + bad);
        // An export is no place for others: deleting it would take them along.
        string export = Path.Combine(directory, "chosen", "take");
        Directory.CreateDirectory(Path.Combine(export, "02-add"));
        File.WriteAllText(Path.Combine(export, "sequence.json"), "{}");
        foreach (string bad in new[] { export, Path.Combine(export, "02-add"), Path.Combine(export, "new", "deeper") })
            Require(RecordingLabel.LibraryProblem(bad, captures)?.Contains("一条录制") == true, "素材文件夹不应能当素材库：" + bad);
        Require(RecordingLabel.LibraryProblem(Path.Combine(directory, "chosen"), captures) == null, "装着素材的文件夹应能当素材库。");
        RecordingLabel.RequireWritable(chosen);
        Require(Directory.Exists(chosen) && !Directory.EnumerateFileSystemEntries(chosen).Any(), "检查写入后留下了文件。");
        File.WriteAllText(Path.Combine(directory, "a-file"), "");
        Expect(() => RecordingLabel.RequireWritable(Path.Combine(directory, "a-file", "x")), "素材库位置");

        string Row(string name, string? group, string? effect, string at, string more = "") => System.Text.Json.JsonSerializer.Serialize(new
        {
            folder = @"D:\" + group + @"\" + name, name, index = "", frames = 1, formats = Array.Empty<string>(), raw = "packed", group, effect, recordedAt = at, bytes = 5L << 30, modified = 7,
        }).TrimEnd('}') + more + "}";
        var rows = GenericSequence.ParseExports(System.Text.Encoding.UTF8.GetBytes("{\"exports\":[" + string.Join(',',
            Row("a1", "甲", "vfx/a.avfx", "2026-12-24T23:00:00+09:00"), Row("a3", "甲", "vfx/a.avfx", "2026-12-25T01:00:00+09:00"), Row("a2", "甲", "vfx/a.avfx", "2026-12-25T00:00:00+08:00"),
            Row("b", "乙", "vfx/a.avfx", "2026-12-25T02:00:00+09:00"), Row("c", "甲", "vfx/c.avfx", "2026-12-25T02:00:00+09:00"),
            Row("old1", null, "vfx/d.avfx", ""), Row("old2", null, "vfx/d.avfx", ""), Row("n1", "甲", null, ""), Row("n2", "甲", null, ""),
            Row("p1", "甲", "vfx/p.avfx", ""), Row("p2", "甲", "vfx/p.avfx", "", ",\"interrupted\":\"x\"")) + "]}"));
        Require(rows[0].Bytes == 5L << 30 && rows[5].RecordedAt == null && rows[5].Taken.ToUnixTimeSeconds() == 7, "素材的大小或时间没有读到。");
        Require(GenericSequence.Repeats(rows) is [{ } same] && same.Select(e => e.Name).SequenceEqual(["a3", "a2", "a1"]),
            "只有同一分组里的同一个特效算重复，最新的在前；不能删的不算。");
        Require(GenericSequence.RemovalText("{\"schema\":\"vfx-recorder-removal-v1\",\"removed\":2,\"bytes\":1048576,\"failed\":0,\"errors\":[]}") is { } fine &&
            fine.Contains("2 次") && !fine.Contains("没有删除"), "删除结果错误。");
        Require(GenericSequence.RemovalText("{\"schema\":\"vfx-recorder-removal-v1\",\"removed\":0,\"bytes\":0,\"failed\":1,\"errors\":[\"塔：正被使用\"]}") ==
            "有 1 次没有删除：塔：正被使用。", "删除失败没有说明。");
        Expect(() => GenericSequence.RemovalText("{}"), "版本不一致");
        // What was listed goes along, so that a folder that has changed hands is not deleted.
        var listed = GenericSequence.ParseExports(System.Text.Encoding.UTF8.GetBytes("{\"exports\":[" + Row("a\"1", "甲", null, "", ",\"token\":\"t-1\"") + "," + Row("a2", "甲", null, "") + "]}"));
        using var sent = System.Text.Json.JsonDocument.Parse(GenericSequence.RemovalList(listed));
        Require(sent.RootElement.EnumerateArray().Select(t => (t.GetProperty("folder").GetString(), t.GetProperty("token").GetString())).SequenceEqual(
            [(@"D:\甲\a""1", "t-1"), (@"D:\甲\a2", null)]), "删除时没有带上录制编号。");
        // Checked in full, and nothing there is not complete.
        string States(string exr, string h264) => Row("v", "甲", null, "", ",\"formatStates\":{\"exr\":{\"state\":\"" + exr + "\",\"detail\":\"缺少 1 个文件\"},\"h264\":{\"state\":\"" + h264 + "\",\"detail\":\"\"}}")
            .Replace("\"formats\":[]", exr == "verified" ? "\"formats\":[\"exr\"]" : "\"formats\":[]");
        string Verified(string exr, string h264) => GenericSequence.ParseExports(System.Text.Encoding.UTF8.GetBytes("{\"exports\":[" + States(exr, h264) + "]}"))[0].VerifiedText;
        Require(Verified("verified", "missing") == "所列格式完整。" && Verified("missing", "missing").Contains("没有找到") && Verified("damaged", "missing").Contains("缺少 1 个文件"), "核验结果的说法不对。");
    }

    // 0.8.0 (S7): the still tool's arguments and its result line.
    private static void Stills(string directory)
    {
        Require(GenericSequence.StillArguments("a.json", "out", 7, "dark", 512).SequenceEqual(
            ["--index", "a.json", "--still", "out", "--still-frame", "7", "--still-backing", "dark", "--still-size", "512"]), "静态图参数不符。");
        string folder = Path.Combine(directory, "still-export"), stills = Path.Combine(folder, "04-still");
        Directory.CreateDirectory(stills);
        string file = Path.Combine(stills, "still_0007_dark_512.png");
        File.WriteAllText(file, "png");
        string Line(string path, double worst, bool small) => "log\n" + System.Text.Json.JsonSerializer.Serialize(new
        {
            file = path, frame = 7, width = 300, height = 200, backing = "dark", meanError = 0.42, p99Error = worst, smallerThanAsked = small,
        }) + "\n";
        var good = GenericSequence.ReadStill(Line(file, 2, false), folder);
        Require(good is { Frame: 7, Width: 300, Height: 200, MeanError: 0.42 } && good.Summary.Contains("平均误差 0.4") &&
            !good.Summary.Contains("近似") && !good.Summary.Contains("放大"), "静态图结果说明错误。");
        var rough = GenericSequence.ReadStill(Line(file, 90, true), folder);
        Require(rough.Summary.Contains("近似") && rough.Summary.Contains("没有放大"), "误差较大或尺寸不足时应说明。");
        Expect(() => GenericSequence.ReadStill(Line(Path.Combine(directory, "elsewhere.png"), 2, false), folder), "导出目录");
        Expect(() => GenericSequence.ReadStill("{\"file\":" + System.Text.Json.JsonSerializer.Serialize(file) + "}", folder), "不完整");
    }

    // 0.9: where a take can go round, how that looks, and what is made of it.
    private static void Loops(string directory)
    {
        string look = Path.Combine(directory, "loop-look"), folder = Path.Combine(directory, "loop-export");
        Directory.CreateDirectory(look);
        Directory.CreateDirectory(folder);
        Require(GenericSequence.FindLoopArguments("a.json", "out", look).SequenceEqual(["--index", "a.json", "--find-loops", "out", "--loop-preview", look,
            "--progress", Path.Combine(look, "progress.json")]), "查找循环点的参数不符。");
        Require(GenericSequence.LoopArguments("a.json", "out", 4, 10, ["prores"], " f.exe ", look).SequenceEqual(["--index", "a.json", "--loop", "out", "--loop-start", "4",
            "--loop-end", "10", "--formats", "prores", "--ffmpeg", "f.exe", "--progress", Path.Combine(look, "progress.json")]), "做循环的参数不符。");
        Require(GenericSequence.LoopFormats(["exr", "h264", "prores"]).SequenceEqual(["h264", "prores"]) && GenericSequence.LoopFormats(["exr"]).SequenceEqual(["h264"]), "循环只有视频格式。");

        void Answer(string loops, string reason = "null", string sheets = "[\"loop-1.png\",\"loop-2.png\"]", string timeline = "[0,0,1,2,3,4,5,6,7,8,9,9]") =>
            File.WriteAllText(Path.Combine(look, "loops.json"), "{\"loops\":[" + loops + "],\"fps\":60,\"timeline\":" + timeline + ",\"reason\":" + reason +
                ",\"preview\":{\"sheets\":" + sheets + ",\"columns\":3,\"rows\":2,\"width\":40,\"height\":20}}");
        const string point = "{\"start\":4,\"end\":10,\"seconds\":1.58,\"quality\":\"close\",\"difference\":1.2,\"ratio\":0.9,\"fade\":2}";
        File.WriteAllText(Path.Combine(look, "loop-1.png"), "png");
        File.WriteAllText(Path.Combine(look, "loop-2.png"), "png");
        Answer(point + "," + point.Replace("close", "visible"));
        var found = GenericSequence.ReadLoops(look);
        Require(found.Loops.Length == 2 && found.Loops[0].Text.Contains("1.58 秒") && found.Loops[1].Text.Contains("先看预览") && !found.Loops[0].Text.Contains("先看预览"), "循环点的说明错误。");
        // Ticks 4 to 9 go round; 8 and 9 fade into 2 and 3.
        var at = Enumerable.Range(0, 7).Select(i => found.At(found.Loops[0], (i + 0.5) / 60)).ToArray();
        Require(at.Select(a => a.Frame).SequenceEqual([3, 4, 5, 6, 7, 8, 3]) && at.Select(a => a.Into).SequenceEqual([-1, -1, -1, -1, 1, 2, -1]) &&
            Math.Abs(at[4].Share - 1 / 3f) < 0.001 && Math.Abs(at[5].Share - 2 / 3f) < 0.001, "循环预览的顺序或淡化错误。");
        Require(found.SheetsOf(found.Loops[0]).SequenceEqual([0, 1]) && found.Sheets.Length == 2, "循环预览用到的图不对。");

        foreach (var (bad, why) in new[] { (point.Replace("\"end\":10", "\"end\":13"), "end"), (point.Replace("\"start\":4", "\"start\":1"), "start"), (point.Replace("\"fade\":2", "\"fade\":7"), "fade") })
        {
            Answer(bad);
            Expect(() => GenericSequence.ReadLoops(look), "不完整");
        }
        Answer(point, sheets: "[\"loop-1.png\",\"../loop-2.png\"]");
        Expect(() => GenericSequence.ReadLoops(look), "不完整");
        Answer(point, sheets: "[\"loop-1.png\"]");   // frames 6 to 9 are on no sheet
        Expect(() => GenericSequence.ReadLoops(look), "不完整");
        File.WriteAllText(Path.Combine(look, "loops.json"), "{\"loops\":[],\"fps\":60,\"timeline\":[0,1],\"reason\":\"ends\"}");
        Require(GenericSequence.ReadLoops(look) is { Loops.Length: 0 } gone && gone.Nothing.Contains("自己结束"), "会结束的特效应说明原因。");
        File.WriteAllText(Path.Combine(look, "loops.json"), "{\"loops\":[],\"fps\":60,\"timeline\":[0,1],\"reason\":\"none\"}");
        Require(GenericSequence.ReadLoops(look).Nothing.Contains("录长一些"), "没有循环点时应说明怎么办。");

        string made = Path.Combine(folder, "05-循环_1.6秒");
        Directory.CreateDirectory(made);
        string Line(string path, int start = 4) => "log\n" + System.Text.Json.JsonSerializer.Serialize(new { schema = "effect-loop/1", start, end = 10, seconds = 1.58, compSeconds = 60, folder = path }) + "\n";
        Require(GenericSequence.ReadLoop(Line(made), folder, 4, 10) is { Seconds: 1.58, CompSeconds: 60 } done && done.Folder == made && done.Summary.Contains("05-循环_1.6秒"), "循环结果错误。");
        Expect(() => GenericSequence.ReadLoop(Line(directory), folder, 4, 10), "导出目录");
        Expect(() => GenericSequence.ReadLoop(Line(made, 5), folder, 4, 10), "不符");
    }

    // 0.8.0-dev: ":ref" only for manual takes, only when asked and advertised.
    private static void ReferenceRequestFlag()
    {
        using var supported = System.Text.Json.JsonDocument.Parse("{\"referenceSupported\":true}");
        using var old = System.Text.Json.JsonDocument.Parse("{}");
        bool saved = FanSequenceBridge.ReferenceRequested;
        try
        {
            FanSequenceBridge.ReferenceRequested = true;
            Require(FanSequenceBridge.WantsReference(supported.RootElement, true), "开启参考后，手动录制应请求参考。");
            Require(!FanSequenceBridge.WantsReference(supported.RootElement, false), "非手动录制不应请求参考。");
            Require(!FanSequenceBridge.WantsReference(old.RootElement, true), "旧扩展未声明支持时不应请求参考。");
            FanSequenceBridge.ReferenceRequested = false;
            Require(!FanSequenceBridge.WantsReference(supported.RootElement, true), "未开启参考时不应请求参考。");
        }
        finally { FanSequenceBridge.ReferenceRequested = saved; }
        using var faulted = System.Text.Json.JsonDocument.Parse("{\"testFaultsActive\":true}");
        Require(FanSequenceBridge.ReadTestFaults(faulted.RootElement), "准备信号声明了测试故障注入时应提示。");
        Require(!FanSequenceBridge.ReadTestFaults(old.RootElement), "旧扩展没有该字段时不应提示。");
        using var allowedOnly = System.Text.Json.JsonDocument.Parse("{\"testFaultsAllowed\":true,\"testFaultsActive\":false}");
        Require(!FanSequenceBridge.ReadTestFaults(allowedOnly.RootElement), "只允许而未启用故障注入时不应提示。");
        using var labReserve = System.Text.Json.JsonDocument.Parse("{\"testFaultsActive\":false,\"labReferenceDiskReserveGiB\":900}");
        Require(FanSequenceBridge.ReadTestFaults(labReserve.RootElement), "实验室磁盘限制也应提示。");
        using var noReserve = System.Text.Json.JsonDocument.Parse("{\"testFaultsActive\":false,\"labReferenceDiskReserveGiB\":0}");
        Require(!FanSequenceBridge.ReadTestFaults(noReserve.RootElement), "没有实验室限制时不应提示。");
        using var staged = System.Text.Json.JsonDocument.Parse(
            "{\"referenceSupported\":true,\"referenceModes\":[\"selected_interval\",\"stage_rule_c_experimental\"]}");
        bool savedStage = FanSequenceBridge.StageRequested;
        try
        {
            FanSequenceBridge.ReferenceRequested = FanSequenceBridge.StageRequested = true;
            Require(FanSequenceBridge.WantsStage(staged.RootElement, true), "开启诊断后，手动录制应请求阶段窗口。");
            Require(!FanSequenceBridge.WantsStage(supported.RootElement, true), "扩展未声明阶段窗口时不应请求。");
            Require(!FanSequenceBridge.WantsStage(staged.RootElement, false), "非手动录制不应请求阶段窗口。");
            FanSequenceBridge.ReferenceRequested = false;
            Require(!FanSequenceBridge.WantsStage(staged.RootElement, true), "未开启参考时不应请求阶段窗口。");
            var request = new FanSequenceRequest(null!, 1, "t", "r", ManualStop: true) { Reference = true, Stage = true };
            Require(request.ReferenceSuffix == ":ref-stage", "阶段窗口后缀应为 :ref-stage。");
            Require((request with { Stage = false }).ReferenceSuffix == ":ref", "参考后缀应为 :ref。");
            Require((request with { Continuous = true }).ReferenceSuffix == ":ref-stage-burst", "连续诊断后缀应为 :ref-stage-burst。");
            Require((request with { Stage = false, Continuous = true }).ReferenceSuffix == ":ref-burst", "连续诊断后缀应为 :ref-burst。");
            using var sampled = System.Text.Json.JsonDocument.Parse(
                "{\"referenceSupported\":true,\"referenceSampling\":[\"head_then_doubling\",\"continuous\"]}");
            FanSequenceBridge.ReferenceRequested = FanSequenceBridge.ContinuousRequested = true;
            Require(FanSequenceBridge.WantsContinuous(sampled.RootElement, true), "开启连续诊断后应请求连续采集。");
            Require(!FanSequenceBridge.WantsContinuous(supported.RootElement, true), "扩展未声明连续采集时不应请求。");
        }
        finally
        {
            FanSequenceBridge.ReferenceRequested = saved;
            FanSequenceBridge.StageRequested = savedStage;
            FanSequenceBridge.ContinuousRequested = false;
        }
    }

    // 0.7.1: 0.7.0 kept the first 32 candidates and showed that as the total.
    // 45 complete blends (one of them a short glow seen in a single sample,
    // sorted after the 40 steady ones) plus 6 relit passes: all must be listed.
    private static void ManyCandidates(string directory)
    {
        string folder = Path.Combine(directory, "generic-many");
        Directory.CreateDirectory(folder);
        var session = new FanProbeSession(4343, new DateTime(2026, 12, 2, 0, 0, 0, DateTimeKind.Utc), folder);
        static string Key(int i) => (0x1000000000000000UL + (ulong)i).ToString("x16");
        const string glow = "9999999999999999";
        JsonObject Row(int n, string key, bool blend, int mask) => new()
        {
            ["type"] = "draw_indexed", ["sequence"] = n, ["drawOrdinal"] = n, ["elementCount"] = 6,
            ["blendEnabled"] = blend, ["srcBlend"] = 5, ["dstBlend"] = 6, ["blendOp"] = 1, ["writeMask"] = mask, ["genericDrawKey"] = key,
        };
        void Report(int shot, IEnumerable<JsonObject> rows) => File.WriteAllText(
            Path.Combine(folder, session.Stem + (shot == 1 ? "" : $"-shot-{shot}") + ".json"),
            new JsonObject { ["hostExecutable"] = FanProbeSession.Host, ["processId"] = session.ProcessId,
                ["sessionShot"] = shot, ["events"] = new JsonArray(rows.Select(r => (JsonNode)r).ToArray()) }.ToJsonString());
        const int steadyCount = 156;   // with the glow, 29 more than one take holds
        var steady = Enumerable.Range(0, steadyCount).Select(Key).ToArray();
        var relit = Enumerable.Range(1000, 6).Select(Key).ToArray();
        Report(2, []);
        foreach (int shot in new[] { 5, 6, 7 })
        {
            var rows = steady.Select((k, i) => Row(i, k, true, 15)).Concat(relit.Select((k, i) => Row(400 + i, k, true, 7))).ToList();
            if (shot == 6) rows.Add(Row(500, glow, true, 15));
            Report(shot, rows);
        }
        string comparison = Path.Combine(folder, "comparison.json");
        File.WriteAllText(comparison, new JsonObject
        {
            ["session"] = session.Stem,
            ["empty"] = new JsonArray(new JsonObject { ["shotNumber"] = 2 }),
            ["playing"] = new JsonArray(new JsonObject { ["shotNumber"] = 5 }, new JsonObject { ["shotNumber"] = 6 },
                new JsonObject { ["shotNumber"] = 7 }),
        }.ToJsonString());
        var plan = GenericSequence.Collect(comparison, session);
        int at = Array.FindIndex(plan.Keys, k => k.Key == glow);
        Require(plan.Keys.Length == 163, $"应列出全部 163 组候选，实际 {plan.Keys.Length}。");
        Require(at >= 33, $"测试前提：短暂发光应排在第 33 位之后（实际第 {at + 1} 位）。");
        Require(plan.Keys[at].Default && plan.Keys[at].Label.Contains("仅 1 张"), "短暂发光应是可识别的完整混合候选。");
        Require(plan.CountText.Contains("163") && plan.CountText.Contains("157"), "候选计数应显示真实总数：" + plan.CountText);
        Require(plan.Defaults().Length == GenericSequence.MaxKeys && !plan.Defaults().Contains(glow), "默认只预选一次能录的组数。");
        Require(plan.DefaultOverflowNotice is { } n && n.Contains("157") && n.Contains("29"), "超过上限时应说明有多少组未预选。");
        foreach (var (limit, works) in new[] { (16, true), (128, true), (0, false) })
        {
            using var ready = System.Text.Json.JsonDocument.Parse($"{{\"genericOperationSupported\":true,\"genericOperationMaxKeys\":{limit},\"genericOperationMaxFrames\":360}}");
            Require(GenericSequence.Supported(ready.RootElement) == works && GenericSequence.KeyLimit(ready.RootElement) == limit, "旧采集扩展应能继续录，但按它自己的上限。");
        }
    }

    // 0.7.1: the scan list carries per-format integrity and interrupted re-exports;
    // lists written by 0.7.0 (no states) still parse.
    private static void ExportListStates()
    {
        const string list = """
            {"exports":[{"folder":"F","name":"a-generic-AE","index":"I","frames":3,"formats":["exr"],"raw":"packed",
              "formatStates":{"exr":{"state":"verified","detail":"SHA-256 与记录一致"},
                              "h264":{"state":"damaged","detail":"03-video/add.mp4：文件被截断"},
                              "prores":{"state":"missing","detail":""}},
              "interrupted":"D:/cap/.fan-reexport-backup-a"},
             {"folder":"G","name":"old-generic-AE","index":"J","frames":2,"formats":["h264"],"raw":"raw"},
             {"folder":"H","name":"b-generic-AE","index":"","frames":null,"formats":[],"formatStates":{},"raw":"unknown",
              "interrupted":"D:/cap/.fan-reexport-backup-b2","interruptedBackups":["D:/cap/.fan-reexport-backup-b2","D:/cap/.fan-reexport-backup-b1"],
              "manifest":"missing","next":"上次补导出没有完成，原来的素材保存在：D:/cap/.fan-reexport-backup-b2（另有 1 个较早的备份目录）。"}]}
            """;
        var rows = GenericSequence.ParseExports(System.Text.Encoding.UTF8.GetBytes(list));
        Require(rows.Length == 3, "导出列表解析错误。");
        // 0.7.1 review: a pending backup blocks re-export; an entry from the journal alone is listed with unknown frames.
        Require(!rows[0].CanExport && rows[0].PendingText!.Contains("D:/cap/.fan-reexport-backup-a") && rows[1].CanExport,
            "有待恢复备份的录制不应允许再次补导出。");
        Require(rows[2].Frames < 0 && rows[2].FramesText == "帧数未知" && !rows[2].ManifestReadable && !rows[2].CanExport &&
            rows[2].ManifestText!.Contains("不存在") && rows[2].BackupCount == 2 && rows[2].PendingText!.Contains("另有 1 个"),
            "仅凭补导出日志列出的条目解析错误：" + rows[2].FramesText + " / " + rows[2].ManifestText + " / " + rows[2].PendingText);
        foreach (var blocked in new[] { rows[0], rows[2] })
        {
            bool refused = false;
            try { GenericSequence.ReexportAsync(null, blocked, ["h264"], true, null, false, System.Threading.CancellationToken.None).GetAwaiter().GetResult(); }
            catch (InvalidDataException e) { refused = e.Message.Contains("备份"); }
            Require(refused, "界面不应为待恢复的录制启动补导出：" + blocked.Name);
        }
        Require(rows[0].HaveText == GenericSequence.FormatName("exr") + "（已核验）" && rows[0].Damaged.SequenceEqual(["h264"]) &&
            rows[0].DamagedText!.Contains("截断") && rows[0].Interrupted == "D:/cap/.fan-reexport-backup-a",
            "格式状态或中断备份解析错误：" + rows[0].HaveText + " / " + rows[0].DamagedText + " / " + rows[0].Interrupted);
        Require(rows[1].States == null && rows[1].HaveText.Contains("已发现文件") && rows[1].DamagedText == null && rows[1].Interrupted == null,
            "0.7.0 的列表格式应仍可解析。");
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
