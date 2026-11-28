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
        const string crack = "a95daf1c807759db", smoke1 = "70c618d71f22a3ab", smoke2 = "1111111111111111",
            scenery = "2222222222222222", outside = "3333333333333333";
        JsonObject Row(int sequence, int count, bool blend, string? key) => new()
        {
            ["type"] = "draw_indexed", ["sequence"] = sequence, ["drawOrdinal"] = sequence, ["elementCount"] = count,
            ["blendEnabled"] = blend, ["srcBlend"] = blend ? 5 : 2, ["dstBlend"] = blend ? 6 : 1, ["blendOp"] = 1,
            ["writeMask"] = 15, ["genericDrawKey"] = key,
        };
        void Report(int shot, params JsonObject[] rows) => File.WriteAllText(
            Path.Combine(folder, session.Stem + (shot == 1 ? "" : $"-shot-{shot}") + ".json"),
            new JsonObject { ["hostExecutable"] = FanProbeSession.Host, ["processId"] = session.ProcessId,
                ["sessionShot"] = shot, ["events"] = new JsonArray(rows) }.ToJsonString());
        // Smoke keeps one generic key per emitter while its element count changes.
        Report(8, Row(132, 240, true, crack), Row(150, 960, true, smoke1), Row(151, 4347, false, scenery),
            Row(400, 240, true, outside));
        Report(9, Row(133, 240, true, crack), Row(152, 960, true, smoke2));
        JsonObject State(int count, bool blend) => new()
        {
            ["type"] = "draw_indexed", ["elementCount"] = count, ["blendEnabled"] = blend, ["srcBlend"] = blend ? 5 : 2,
            ["dstBlend"] = blend ? 6 : 1, ["blendOp"] = 1, ["writeMask"] = 15,
        };
        JsonObject Shot(int shot, int first, int last) => new() { ["shotNumber"] = shot, ["firstSequence"] = first, ["lastSequence"] = last };
        string comparison = Path.Combine(folder, "comparison.json");
        void Comparison(string stem) => File.WriteAllText(comparison, new JsonObject
        {
            ["session"] = stem,
            ["candidates"] = new JsonArray(
                new JsonObject { ["state"] = State(240, true), ["changedShots"] = new JsonArray(Shot(8, 130, 134), Shot(9, 130, 134)) },
                new JsonObject { ["state"] = State(960, true), ["changedShots"] = new JsonArray(Shot(8, 150, 150), Shot(9, 152, 152)) },
                new JsonObject { ["state"] = State(4347, false), ["changedShots"] = new JsonArray(Shot(8, 151, 151)) },
                new JsonObject { ["state"] = State(60, true), ["changedShots"] = new JsonArray(Shot(9, 1, 2)) }),
        }.ToJsonString());

        Comparison(session.Stem);
        var plan = GenericSequence.Collect(comparison, session);
        Require(plan.Families.Length == 3, "没有键的候选不应成为录制组。");
        Require(plan.Keys(false).SequenceEqual([crack, smoke1, smoke2]), "默认应只收混合候选在变化范围内的键，并去重。");
        Require(plan.Keys(true).SequenceEqual([crack, smoke1, smoke2, scenery]), "勾选后应加入不混合候选。");
        Require(!plan.Keys(true).Contains(outside), "变化范围外的同状态绘制不应被收入。");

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
        File.WriteAllText(index, Index("complete", crack, smoke1).ToJsonString());
        var take = GenericSequence.ReadCompleted(request, [crack, smoke1], 4);
        Require(take.Frames == 2 && take.AffineMismatchFrames.SequenceEqual([1]) && take.StopReason == "user", "通用索引解析错误。");
        Expect(() => GenericSequence.ReadCompleted(request, [smoke1, crack], 4), "标识");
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
