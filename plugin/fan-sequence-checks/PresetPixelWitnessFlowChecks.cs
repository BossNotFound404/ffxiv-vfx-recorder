using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using RoundTableStudio;
using VfxRecorder;

internal static class PresetPixelWitnessFlowChecks
{
    private const string IdentitySession = "123456789abcdef0123456789abcdef0";

    internal static async Task RunAsync(string folder)
    {
        var root = Directory.CreateDirectory(Path.Combine(folder, "单笔像素回归"));
        var session = new FanProbeSession(12345, DateTime.UtcNow.AddMinutes(-2), root.FullName);
        var reports = new List<string>();
        for (int shot = 1; shot <= 5; ++shot)
        {
            var request = Shot(session, shot);
            bool visible = shot > 3;
            var frame = Frame(request, visible);
            string file = Path.GetFileName(request.Report) + ".swapchain.rgba8";
            frame["terminalColor"] = JsonSerializer.SerializeToNode(new
            {
                status = "captured", stage = "swapchain_before_reshade_and_dxgi_present", layout = "rgba8",
                viewFormat = 28, resourceFormat = 28, srgb = false, sampleCount = 1, x = 0, y = 0,
                width = 16, height = 16, targetWidth = 16, targetHeight = 16, rowBytes = 64, file,
            });
            Publish(request.Report, frame);
            var pixels = new byte[16 * 16 * 4];
            for (int i = 0; i < pixels.Length; i += 4)
            {
                pixels[i] = visible ? (byte)175 : (byte)30;
                pixels[i + 3] = 255;
            }
            File.WriteAllBytes(Path.Combine(root.FullName, file), pixels);
            reports.Add(request.Report);
        }
        string result = Path.Combine(root.FullName, "comparison.json");
        PresetDrawComparison.Analyze(reports.Take(2).ToArray(), reports.Skip(2).ToArray(), "vfx/tests/aurora.avfx", result);
        var comparison = JsonNode.Parse(File.ReadAllBytes(result))!;
        var groups = PresetPixelWitness.Candidates(Element(comparison));
        Require(groups.Length == 2 && groups.Select(c => c.Ordinals.Single()).Order().SequenceEqual([2, 3]),
            "Expected both independent alpha equations for a generic effect absent from both control cases.");
        var hiddenFromDisplay = comparison.DeepClone();
        hiddenFromDisplay["candidates"] = new JsonArray();
        Require(PresetPixelWitness.Candidates(Element(hiddenFromDisplay)).Length == 2, "Display rows must not constrain probing.");
        var olderReport = comparison.DeepClone().AsObject();
        olderReport.Remove("pixelCandidates");
        Require(PresetPixelWitness.Candidates(Element(olderReport)).Length == 2, "Stored comparison rows must remain usable.");

        void Exclude(string reason, Action<JsonNode> edit)
        {
            var work = comparison.DeepClone();
            var list = work["pixelCandidates"]!.AsArray();
            list.RemoveAt(1);
            edit(list[0]!);
            Require(PresetPixelWitness.Candidates(Element(work)).Length == 0, reason);
        }
        Exclude("A draw present in an empty frame must be excluded.", g => g["emptyMaximum"] = 1);
        Exclude("A draw present while playback is visually unchanged must be excluded.", g => g["unchangedPlayingMaximum"] = 1);
        Exclude("One visible shot counted twice is not repetition.", g => g["changedShots"]![1]!["shotNumber"] = g["changedShots"]![0]!["shotNumber"]!.DeepClone());
        Exclude("A depth-only pass cannot supply color.", g => g["drawIdentity"]!["mayWriteColor"] = false);
        Exclude("A predicated draw cannot be nominated.", g => g["drawIdentity"]!["predicated"] = true);
        Exclude("RGB needs the source alpha factor.", g => g["state"]!["srcBlend"] = 2);
        Exclude("RGB needs inverse source alpha at the destination.", g => g["state"]!["dstBlend"] = 2);
        Exclude("Alpha needs inverse source alpha at the destination.", g => g["state"]!["dstAlphaBlend"] = 2);
        Exclude("Unsupported source-alpha equation.", g => g["state"]!["srcAlphaBlend"] = 5);
        Exclude("Missing output channels cannot be reconstructed.", g => g["state"]!["writeMask"] = 7);

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        var current = Shot(session, 6);
        Ready(current, true);
        var task = PresetFrameSampler.CapturePairAsync(session, 2, 5, timeout.Token);
        await WaitArm(current, timeout.Token);
        Require(File.ReadAllBytes(current.ArmPath).SequenceEqual(Encoding.ASCII.GetBytes(current.Token + ":draw-pair:2")),
            "The native exclusive arm must contain the exact token, mode and ordinal.");
        var paired = Paired(current, 2);
        Publish(current.Report, paired);
        var path = await task;
        Require(path == current.Report, "Read a different shot's report.");
        Require(PresetPixelWitness.Matches(Element(JsonNode.Parse(File.ReadAllBytes(path!))!), groups, IdentitySession, 2),
            "Independent repeated candidate was not confirmed by its selected draw.");
        Require(PresetPixelWitness.Matches(Element(Paired(current, 3)), groups, IdentitySession, 3),
            "An independently measured ONE source-alpha blend was rejected.");
        Require(!PresetPixelWitness.Matches(Element(paired), groups, "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa", 2),
            "Accepted IDs belonging to a different native identity session.");
        Require(!PresetPixelWitness.Matches(Element(paired), groups, IdentitySession, 3), "Accepted a different requested ordinal.");
        void Mismatch(string reason, Action<JsonNode> change)
        {
            var altered = paired.DeepClone();
            change(altered);
            Require(!PresetPixelWitness.Matches(Element(altered), groups, IdentitySession, 2), reason);
        }
        Mismatch("Accepted a different shader-resource binding.", f => f["events"]![1]!["identity"]!["psSrvs"]![0]!["viewId"] = 90);
        Mismatch("Accepted a different target view.", f => f["events"]![1]!["identity"]!["renderTargets"]![0]!["viewId"] = 93);
        Mismatch("Accepted a mismatched native RT0.", f => f["drawPair"]!["rt0MatchesEvent"] = false);
        Mismatch("Accepted zero measured RGB changes.", f => f["events"]![1]!["pixelCapture"]!["rgbByteChangedPixels"] = 0);
        Mismatch("Accepted a sample which did not forward the native draw.", f => f["events"]![1]!["pixelCapture"]!["forwarded"] = false);

        var legacy = Shot(session, 7);
        Ready(legacy, null);
        Require(await PresetFrameSampler.CapturePairAsync(session, 2, 6, timeout.Token) == null && !File.Exists(legacy.ArmPath),
            "Legacy drawIdentitySupported alone must never arm a pair.");
        var limited = Shot(session, 8);
        Ready(limited, true);
        foreach (int outside in new[] { 0, 8193 })
            Require(await PresetFrameSampler.CapturePairAsync(session, outside, 7, timeout.Token) == null && !File.Exists(limited.ArmPath),
                "Published an ordinal outside the native capability.");
        string otherCommand = limited.Token + ":draw-identity";
        File.WriteAllText(limited.ArmPath, otherCommand);
        await Reject<InvalidOperationException>(PresetFrameSampler.CapturePairAsync(session, 2, 7, timeout.Token));
        Require(File.ReadAllText(limited.ArmPath) == otherCommand, "Another caller's arm was replaced.");

        foreach (int shot in new[] { 9, 10 })
        {
            var corrupt = Shot(session, shot);
            Ready(corrupt, true);
            var waiting = PresetFrameSampler.CapturePairAsync(session, 2, shot - 1, timeout.Token);
            await WaitArm(corrupt, timeout.Token);
            var wrong = shot == 9 ? Frame(corrupt, true) : Paired(corrupt, 3);
            Publish(corrupt.Report, wrong);
            await Reject<InvalidDataException>(waiting);
        }

        const string key = "0123456789abcdef";
        var keyed = Shot(session, 11);
        Ready(keyed, true, keyedPacket: true);
        var byKey = PresetFrameSampler.CapturePairAsync(session, 2, 10, timeout.Token, true, key);
        await WaitArm(keyed, timeout.Token);
        Require(File.ReadAllText(keyed.ArmPath) == keyed.Token + ":draw-key-packet:" + key,
            "Packet selection must use the negotiated key and keep the full arm token.");
        var moved = Paired(keyed, 3);
        var pair = moved["drawPair"]!;
        pair["requestedOrdinal"] = null; pair["requestedKey"] = key; pair["matchedOrdinal"] = 3;
        pair["packetRequested"] = true; pair["keyMatchCount"] = 1;
        moved["events"]![2]!["drawKey"] = key;
        moved["events"]![2]!["pixelCapture"]!["captureRule"] = "first_matching_session_draw_key";
        Publish(keyed.Report, moved);
        Require(await byKey == keyed.Report, "Key selection must allow the matching row to move.");
        var eligible = groups.Select(g => g with { Keys = [key] }).ToArray();
        Require(PresetPixelWitness.FindMatch(Element(moved), eligible, IdentitySession, 3, key) != null,
            "A changed matching row at the resolved ordinal was missed.");
        moved["events"]![0]!["drawKey"] = key; pair["keyMatchCount"] = 2;
        Require(PresetPixelWitness.FindMatch(Element(moved), eligible, IdentitySession, 3, key) == null,
            "Accepted a later draw instead of the first matching key.");
    }

    private static JsonElement Element(JsonNode node) => JsonSerializer.SerializeToElement(node);
    private static FanSequenceRequest Shot(FanProbeSession session, int shot) =>
        new(session, shot, Guid.NewGuid().ToString("N"), Path.Combine(session.Directory,
            session.Stem + (shot > 1 ? $"-shot-{shot}" : "") + ".json"));

    private static JsonObject Frame(FanSequenceRequest request, bool visible)
    {
        var rows = new JsonArray();
        for (int n = 1; n <= (visible ? 3 : 1); n++)
        {
            var srv = Binding(22, 28); srv["slot"] = 2;
            var rt = Binding(25, 10); rt["slot"] = 0;
            var ds = Binding(0, 0);
            ds["bound"] = false; ds["viewFlags"] = 0; ds["defaultState"] = true; ds["depthTestEnabled"] = true;
            ds["stencilTestEnabled"] = false; ds["depthWriteMask"] = 1; ds["stencilWriteMask"] = 255;
            ds["depthMayWrite"] = false; ds["stencilMayWrite"] = false;
            rows.Add(JsonSerializer.SerializeToNode(new
            {
                sequence = n, drawOrdinal = n, type = "draw", elementCount = 3, instances = 1, blendEnabled = true,
                srcBlend = 5, dstBlend = 6, blendOp = 1, srcAlphaBlend = n == 3 ? 2 : 1, dstAlphaBlend = 6,
                alphaBlendOp = 1, writeMask = 15, boundPsViews = 1, psSlotsReflected = true,
                identity = new { status = "complete", vsId = 4, psId = 10+n, predicated = false, psSrvs = new[]{srv},
                    renderTargets = new[]{rt}, colorWriteMasks = new[]{15,15,15,15,15,15,15,15}, depthStencil = ds },
            }));
        }
        return JsonSerializer.SerializeToNode(new
        {
            api = "D3D11", hostExecutable = FanProbeSession.Host, captureMode = "manual", configurationSource = "sidecar",
            processId = request.Session.ProcessId, sessionShot = request.Shot, present = request.Shot * 4,
            width = 16, height = 16, drawCount = rows.Count, drawIndexedCount = 0, detailRowsDropped = 0,
            deferredDrawsObserved = 0, drawIdentityVersion = 1, pixelCaptureMode = PresetDrawIdentity.CaptureMode,
            drawIdentitySession = IdentitySession, drawIdentityStatus = "complete", drawIdentityIncompleteRows = 0,
            indirectDrawsObserved = 0, deferredSubmissionsObserved = 0, events = rows,
        })!.AsObject();
    }

    private static JsonObject Binding(int id, int format)
    {
        int bound = id == 0 ? 0 : 1;
        return JsonSerializer.SerializeToNode(new
        {
            viewId = id, resourceId = id + bound, viewFormat = format, resourceFormat = format, width = 16 * bound,
            height = 16 * bound, depth = bound, arraySize = bound, mipLevels = bound, sampleCount = bound,
            sampleQuality = 0, resourceDimension = 3 * bound, viewDimension = 4 * bound,
        })!.AsObject();
    }

    private static JsonNode Paired(FanSequenceRequest request, int ordinal)
    {
        var json = Frame(request, true);
        json["pixelCaptureMode"] = PresetFrameSampler.PairMode;
        json["drawPair"] = JsonSerializer.SerializeToNode(new { requestedOrdinal = ordinal, directDrawOrdinalCaptured = ordinal,
            status = "captured", selectionComplete = true, rt0MatchesEvent = true, ordinalObserved = true });
        json["events"]![ordinal-1]!["pixelCapture"] = JsonSerializer.SerializeToNode(new { status = "captured",
            forwarded = true, rtIndex = 0, rgbByteChangedPixels = 24 });
        return json;
    }

    private static void Ready(FanSequenceRequest request, bool? support, bool keyedPacket = false)
    {
        var ready = JsonSerializer.SerializeToNode(new { hostExecutable = FanProbeSession.Host, processId = request.Session.ProcessId,
            sessionShot = request.Shot, token = request.Token, configurationSource = "sidecar", drawIdentitySupported = true })!;
        if (support.HasValue) { ready["drawPairSupported"] = support.Value; ready["drawPairMaxOrdinal"] = 8192; }
        if (keyedPacket) { ready["drawKeySupported"] = true; ready["drawPairPacketSupported"] = true; }
        Publish(request.Report + ".ready.json", ready);
    }

    private static void Publish(string path, JsonNode node)
    {
        File.WriteAllText(path + ".writing", node.ToJsonString());
        File.Move(path + ".writing", path);
    }

    private static async Task WaitArm(FanSequenceRequest request, CancellationToken token)
    {
        while (!File.Exists(request.ArmPath)) await Task.Delay(10, token);
    }

    private static async Task Reject<T>(Task task) where T : Exception
    {
        try { await task; }
        catch (T) { return; }
        throw new InvalidOperationException($"Expected {typeof(T).Name} for rejected pair acquisition.");
    }

    private static void Require(bool value, string message)
    {
        if (!value) throw new InvalidOperationException(message);
    }
}
