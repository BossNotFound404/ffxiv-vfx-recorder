using System.Text.Json;
using System.Text.Json.Nodes;
using VfxRecorder;

internal static class PresetDrawComparisonChecks
{
    internal static void Run(string directory)
    {
        string folder = Directory.CreateDirectory(Path.Combine(directory, "绘制自检")).FullName;
        string[] blank = [Make(1, 1, 0), Make(2, 3, 0)];
        string cleanPlay = Make(3, 3, 0), strong = Make(4, 4, 255), strongAgain = Make(5, 4, 240);
        var positive = Compare("repeat", blank, [cleanPlay, strong, strongAgain]);
        Require((string?)positive["status"] == "candidate_evidence" && (int?)positive["candidateCount"] == 1 &&
            (int?)positive["changedPlayingCount"] == 2 && (int?)positive["candidates"]![0]!["emptyMaximum"] == 3 &&
            (string?)positive["comparisonMode"] == "legacy_state",
            "应以频率最高的空场样本为基线。");
        Inconclusive(Compare("single", blank, [cleanPlay, strong]), "单张共现不能确立重复候选。");
        Inconclusive(Compare("baseline_max", blank, [Make(6, 2, 240), Make(7, 3, 240)]), "空场已有频率应排除。");
        Inconclusive(Compare("quiet_play", blank, [Make(8, 5, 0), Make(9, 5, 240), Make(10, 5, 240)]),
            "中心未变时也同幅度增加的绘制应排除。");
        Inconclusive(Compare("jitter", blank, [Make(11, 8, 2), Make(12, 8, 2)]), "微小色值抖动应排除。");
        Inconclusive(Compare("moving_noise", [Make(13, 1, 0), Make(14, 1, 200, start: 0, length: 128)],
            [Make(15, 8, 200, start: 128, length: 128), Make(16, 8, 230, start: 128, length: 128)]),
            "同等面积的移动空场噪声应排除。");
        Inconclusive(Compare("duplicate", blank, [strong, strong]), "重复样本应拒绝。");
        string bad = Make(17, 4, 255);
        var node = JsonNode.Parse(File.ReadAllText(bad))!;
        void Invalid(string name)
        {
            File.WriteAllText(bad, node.ToJsonString());
            var result = Compare(name, blank, [strong, bad]);
            Inconclusive(result, name);
            Require(result["candidateCount"] == null, "无效样本应中止整次判定。");
        }
        node["detailRowsDropped"] = 1;
        Invalid("dropped");
        node["detailRowsDropped"] = 0;
        node["events"]![0]!["sequence"] = 2;
        Invalid("sequence_gap");
        node["events"]![0]!["sequence"] = 1;
        var color = node["terminalColor"]!;
        color["rowBytes"] = 63;
        Invalid("row_bytes");
        color["rowBytes"] = 64;
        color["file"] = "../outside.rgba8";
        Invalid("foreign_pixel_file");
        color["file"] = Path.GetFileName(bad) + ".swapchain.rgba8";
        File.WriteAllBytes(bad + ".swapchain.rgba8", [0]);
        Invalid("truncated");
        string foreign = Make(18, 4, 255, stamp: 99999);
        Inconclusive(Compare("mixed_session", blank, [strong, foreign]), "混入其他进程启动时间的样本应排除。");

        string[] namedBlank = [Identity(Make(21, 2, 0)), Identity(Make(22, 2, 0))];
        string[] differentMaterial =
        [
            Identity(Make(23, 2, 240), shaderView: 12),
            Identity(Make(24, 2, 250), shaderView: 12),
        ];
        var material = NamedCandidate(Compare("different_material", namedBlank, differentMaterial), "color");
        Require((int)material["drawIdentity"]!["pixelShaderViews"]![0]!["viewId"]! == 12 &&
            (int)material["changedShots"]![0]!["firstSequence"]! == 1 &&
            (int)material["changedShots"]![0]!["lastSequence"]! == 2 &&
            (int)material["changedShots"]![0]!["totalDraws"]! == 2,
            "同形态、同频次的材质差异应保留实际资源与绘制序号。");
        string unchangingMaterial = Identity(Make(25, 2, 0), shaderView: 12);
        Inconclusive(Compare("same_material_in_control", namedBlank,
            [unchangingMaterial, Identity(Make(26, 2, 240), shaderView: 12), Identity(Make(27, 2, 250), shaderView: 12)]),
            "中心画面未变时已出现的同一身份应计入对照上限。");
        var target = NamedCandidate(Compare("different_target", namedBlank,
            [Identity(Make(28, 2, 240), targetView: 22), Identity(Make(29, 2, 250), targetView: 22)]), "color");
        Require((int)target["drawIdentity"]!["renderTargets"]![0]!["binding"]!["viewId"]! == 22,
            "相同着色器和材质绑定改写不同目标时应分组。");
        var depth = NamedCandidate(Compare("depth_pass", namedBlank,
            [Identity(Make(30, 2, 240), targetView: 0, depthView: 30), Identity(Make(31, 2, 250), targetView: 0, depthView: 30)]),
            "depth_or_stencil");
        Require(!(bool)depth["drawIdentity"]!["mayWriteColor"]! && (bool)depth["drawIdentity"]!["depthStencil"]!["state"]!["depthMayWrite"]!,
            "没有绑定颜色目标时，掩码本身不代表颜色写入。");
        AssertFallback(Compare("mixed_identity_and_legacy", [namedBlank[0], Make(32, 2, 0)],
            [Identity(Make(33, 2, 240), shaderView: 12), Identity(Make(34, 2, 250), shaderView: 12)]),
            "没有身份的空场样本不能让播放对象凭空变成新组。");
        var partial = Identity(Make(35, 2, 0));
        Change(partial, frame => frame["events"]![0]!.AsObject().Remove("identity"));
        AssertFallback(Compare("missing_identity_row", [namedBlank[0], partial],
            [Identity(Make(36, 2, 240), shaderView: 12), Identity(Make(37, 2, 250), shaderView: 12)]),
            "空场漏记的单条身份应降级全部样本。");
        var contradicting = Identity(Make(38, 2, 240), shaderView: 12);
        Change(contradicting, frame => frame["events"]![1]!["identity"]!["psSrvs"]![0]!["width"] = 999);
        AssertFallback(Compare("contradicting_identity", namedBlank,
            [contradicting, Identity(Make(39, 2, 250), shaderView: 12)]),
            "相同资源编号对应不同尺寸时应降级。");
        var reloaded = Identity(Make(40, 2, 240), shaderView: 12);
        Change(reloaded, frame => frame["drawIdentitySession"] = "11111111111111111111111111111111");
        AssertFallback(Compare("different_identity_session", namedBlank,
            [reloaded, Identity(Make(41, 2, 250), shaderView: 12)]),
            "同一游戏进程内采集扩展重载后，对象编号不可比较。");
        var indirect = Identity(Make(42, 2, 240), shaderView: 12);
        Change(indirect, frame => frame["indirectDrawsObserved"] = 1);
        AssertFallback(Compare("contradictory_coverage", namedBlank,
            [indirect, Identity(Make(43, 2, 250), shaderView: 12)]),
            "间接绘制计数与完整状态矛盾时应降级。");
        var deferred = Identity(Make(44, 2, 240), shaderView: 12);
        Change(deferred, frame => frame["deferredSubmissionsObserved"] = 1);
        AssertFallback(Compare("deferred_coverage", namedBlank,
            [deferred, Identity(Make(45, 2, 250), shaderView: 12)]),
            "延迟命令未取得身份时应降级。");

        JsonNode Compare(string name, string[] empty, string[] playing)
        {
            string output = Path.Combine(folder, name + ".json");
            PresetDrawComparison.Analyze(empty, playing, "vfx/omen/eff/synthetic.avfx", output);
            return JsonNode.Parse(File.ReadAllBytes(output))!;
        }

        string Make(int shot, int copies, byte rgb, int start = 0, int length = 256, int stamp = 100000)
        {
            string stem = $"draws-42-{stamp}";
            string name = (shot == 1 ? stem : $"{stem}-shot-{shot}") + ".json";
            string path = Path.Combine(folder, name);
            var events = Enumerable.Range(1, copies).Select(sequence => new
            {
                sequence, type = "draw", elementCount = 6, instances = 1, blendEnabled = true,
                srcBlend = 5, dstBlend = 6, blendOp = 1, srcAlphaBlend = 2, dstAlphaBlend = 6,
                alphaBlendOp = 1, writeMask = 15, boundPsViews = 1, psSlotsReflected = true,
            });
            var terminalColor = new
            {
                status = "captured", stage = "swapchain_before_reshade_and_dxgi_present", layout = "rgba8",
                viewFormat = 28, resourceFormat = 28, srgb = false, sampleCount = 1, x = 0, y = 0,
                targetWidth = 16, targetHeight = 16, width = 16, height = 16, rowBytes = 64,
                file = name + ".swapchain.rgba8",
            };
            File.WriteAllBytes(path, JsonSerializer.SerializeToUtf8Bytes(new
            {
                api = "D3D11", hostExecutable = "ffxiv_dx11.exe", captureMode = "manual", configurationSource = "sidecar",
                processId = 42, sessionShot = shot, present = 10 * shot, width = 16, height = 16, drawCount = copies,
                drawIndexedCount = 0, detailRowsDropped = 0, deferredDrawsObserved = 0, terminalColor, events,
            }));
            byte[] pixels = new byte[16 * 16 * 4];
            for (int i = start; i < start + length; i++) pixels[i * 4] = rgb;
            for (int i = 3; i < pixels.Length; i += 4) pixels[i] = (byte)shot;
            File.WriteAllBytes(path + ".swapchain.rgba8", pixels);
            return path;
        }
    }

    private static JsonNode NamedCandidate(JsonNode result, string pass)
    {
        Require((string?)result["status"] == "candidate_evidence" &&
            (string?)result["comparisonMode"] == "object_identity" && (int?)result["candidateCount"] == 1,
            "有完整身份的重复差异应形成一组候选。");
        var candidate = result["candidates"]![0]!;
        Require((string?)candidate["drawIdentity"]!["pass"] == pass &&
            (int)candidate["emptyMaximum"]! == 0 && (int)candidate["peakAdditional"]! == 2,
            "候选应有正确的写入线索和对照计数。");
        return candidate;
    }

    private static void AssertFallback(JsonNode result, string message)
    {
        Require((string?)result["comparisonMode"] == "legacy_state_fallback" && result["identityFailure"] != null &&
            (int?)result["candidateCount"] == 0, message);
        Inconclusive(result, message);
    }

    private static void Change(string path, Action<JsonNode> update)
    {
        var frame = JsonNode.Parse(File.ReadAllBytes(path))!;
        update(frame);
        File.WriteAllText(path, frame.ToJsonString());
    }

    private static string Identity(string path, int shaderView = 10, int targetView = 20, int depthView = 0)
    {
        Change(path, frame =>
        {
            frame["pixelCaptureMode"] = PresetDrawIdentity.CaptureMode;
            frame["drawIdentityVersion"] = PresetDrawIdentity.Version;
            frame["drawIdentitySession"] = "0123456789abcdef0123456789abcdef";
            frame["drawIdentityStatus"] = "complete";
            frame["drawIdentityIncompleteRows"] = 0;
            frame["indirectDrawsObserved"] = 0;
            frame["deferredSubmissionsObserved"] = 0;
            foreach (var draw in frame["events"]!.AsArray())
            {
                var shader = Binding(shaderView, 28);
                shader["slot"] = 2;
                var target = Binding(targetView, 28);
                target["slot"] = 0;
                var depth = Binding(depthView, 45);
                depth["bound"] = depthView != 0;
                depth["viewFlags"] = 0;
                depth["defaultState"] = true;
                depth["depthTestEnabled"] = true;
                depth["stencilTestEnabled"] = false;
                depth["depthWriteMask"] = 1;
                depth["stencilWriteMask"] = 255;
                depth["depthMayWrite"] = depthView != 0;
                depth["stencilMayWrite"] = false;
                draw!["identity"] = new JsonObject
                {
                    ["status"] = "complete", ["vsId"] = 1, ["psId"] = 2, ["predicated"] = false,
                    ["psSrvs"] = new JsonArray(shader), ["renderTargets"] = targetView == 0 ? new JsonArray() : new JsonArray(target),
                    ["colorWriteMasks"] = new JsonArray(15, 15, 15, 15, 15, 15, 15, 15), ["depthStencil"] = depth,
                };
            }
        });
        return path;
    }

    private static JsonObject Binding(int view, int format)
    {
        bool bound = view != 0;
        return new()
        {
            ["viewId"] = view, ["resourceId"] = bound ? view + 1 : 0, ["viewFormat"] = bound ? format : 0,
            ["resourceFormat"] = bound ? format : 0, ["width"] = bound ? 64 : 0, ["height"] = bound ? 64 : 0,
            ["depth"] = bound ? 1 : 0, ["arraySize"] = bound ? 1 : 0, ["mipLevels"] = bound ? 1 : 0,
            ["sampleCount"] = bound ? 1 : 0, ["sampleQuality"] = 0, ["resourceDimension"] = bound ? 3 : 0,
            ["viewDimension"] = bound ? 4 : 0,
        };
    }

    // Re-run the independently inspected eleven-shot reference session at a caller-supplied location.
    internal static void CheckReference(string firstReport, string output)
    {
        const string suffix = "-shot-2.json";
        if (!firstReport.EndsWith(suffix, StringComparison.Ordinal)) throw new ArgumentException("请输入空场 shot-2 报告路径。");
        string prefix = firstReport[..^suffix.Length];
        string[] Reports(int start, int count) => Enumerable.Range(start, count).Select(i => $"{prefix}-shot-{i}.json").ToArray();
        Console.WriteLine(PresetDrawComparison.Analyze(Reports(2, 3), Reports(5, 8),
            "vfx/monster/gimmick6/eff/z3oy_b0_g19c0c.avfx", output));
        var result = JsonNode.Parse(File.ReadAllBytes(output))!;
        Require((string?)result["status"] == "candidate_evidence" && (int?)result["changedPlayingCount"] == 4,
            "历史实帧应有 4/8 张可见变化。");
        var visible = result["playing"]!.AsArray().Where(frame => (bool)frame!["visibleChange"]!).ToArray();
        Require(visible.Select(f => (int)f!["shotNumber"]!).SequenceEqual([7, 8, 10, 11]) &&
            visible.Select(f => (int)f!["pixelsDifferentFromFirstEmpty"]!).SequenceEqual([262144, 89838, 262144, 88738]),
            "逐帧结果应吻合人工核对的中心 RGB 差异。");
        Require(result["candidates"]!.AsArray().Count(c => c!["changedShotsAboveControls"]!.AsArray().Count == 4) >= 2,
            "历史实帧应能找回贯穿四张画面变化样本的两类候选。");
    }

    private static void Inconclusive(JsonNode result, string message) => Require((string?)result["status"] == "inconclusive", message);
    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
