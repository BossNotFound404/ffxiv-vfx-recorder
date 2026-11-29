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
        Require(plan.Defaults().ToHashSet().SetEquals([crack, smoke]), "默认只勾选至少两张变化样本中的完整混合绘制。");
        var smokeInfo = plan.Keys.Single(k => k.Key == smoke);
        Require(smokeInfo.Shots == 3 && smokeInfo.Label.Contains("12/30/72"), "逐帧变化的粒子数应归到同一标识。");
        Require(plan.Keys.Take(2).All(k => k.Default), "默认勾选的标识应排在前面。");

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
