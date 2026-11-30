using System.Security.Cryptography;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using RoundTableStudio;
using static RoundTableStudio.FanSequenceBridge;

namespace VfxRecorder;

internal static class SamePresentGroup
{
    internal sealed record Witness(int Family, string Key, int ElementCount, string Path, string ReportSha256, int Ordinal, int ChangedRgb)
    {
        public bool StencilDiagnosticEligible { get; init; }
    }
    internal sealed record Draw(int Ordinal, string Key, int Family, int ChangedRgb);
    internal sealed record Review(string Status, string Reason, string? Folder = null, string? ReviewSha256 = null);
    internal sealed record Result(string Status, string Reason, Witness[] Requested, string? Path = null, string? ReportSha256 = null,
        int Present = 0, Draw[]? Draws = null, bool PacketRequested = false, Review? Offline = null)
    {
        public string Summary => Status switch
        {
            "contiguous_evidence" => $"同一帧采到 {Draws!.Length} 笔相邻绘制，已核对中心区前后像素。" + (Offline?.Status switch {
                "group_layers" => $"组内各笔已通过冻结对照，合组 EXR 在 {Offline.Folder} 目录。整组换底仍待实测。",
                "unsupported" or "failed" => $"组内合层未完成（{Short(Offline.Reason)}）。",
                _ => "已保留原生同帧报告，可供离线核对。",
            }) + "整段特效仍待验证。",
            "unsupported" or "insufficient_keys" => "",
            "incompatible_group_outputs" => "本轮至少一组绘制还可能写入深度、模板或其他颜色目标，余下不足两组。已保留各组的单笔像素结果。",
            "not_seen_together" => "本轮没有在同一份完整采样里见到能一起取样的两组绘制，已保留单笔结果。",
            _ => $"同帧取样未形成连续证据（{Reason}）。可在目标重叠时重新采样。",
        };
        private static string Short(string s) => s.Length <= 120 ? s : s[..119] + "…";
    }

    internal static async Task<Result> ReviewAsync(Result result, FileInfo assembly, string parent, CancellationToken token)
    {
        if (result.Status != "contiguous_evidence" || result.Path == null || result.Draws == null) return result;
        var tool = FrozenDrawControls.Find(assembly, "samePresentGroupReviewV1");
        if (tool == null) return result with { Offline = new("tool_unavailable", "当前工具未提供同帧离线核对，已保留原报告。") };
        string folder = Path.Combine(parent, $"group-review-{Guid.NewGuid():N}");
        try
        {
            var cmd = new ProcessStartInfo(tool.Tool) {
                WorkingDirectory = Path.GetDirectoryName(tool.Tool)!, UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardOutput = true, RedirectStandardError = true, StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8,
            };
            foreach (var arg in new[] {"group-review", result.Path, "-o", folder, "--replay", tool.Replay, "--trusted-replay-sha256", tool.ReplaySha256})
                cmd.ArgumentList.Add(arg);
            var run = await FanSequenceExporter.RunToolForResultAsync(cmd, "同帧组离线核对", token).ConfigureAwait(false);
            if (run.ExitCode != 0)
                throw new InvalidDataException(string.IsNullOrWhiteSpace(run.Error) ? $"同帧工具退出，代码 {run.ExitCode}。" : run.Error.Trim());
            byte[] bytes = ReadFile(Path.Combine(folder, "review.json"), 2 * 1024 * 1024);
            string receiptHash = Convert.ToHexStringLower(SHA256.HashData(bytes));
            using var printed = JsonDocument.Parse(run.Output);
            using var doc = JsonDocument.Parse(bytes);
            var root = doc.RootElement;
            string? status = ReadString(root,"status"), reason = ReadString(root,"reason");
            if (ReadString(root, "schema") != "same-present-group-review-v1" || ReadString(root, "sourceSha256") != result.ReportSha256 ||
                !root.GetProperty("ordinals").EnumerateArray().Select(n => n.GetInt32()).SequenceEqual(result.Draws.Select(draw => draw.Ordinal)) ||
                status is not ("group_layers" or "unsupported") || string.IsNullOrWhiteSpace(reason) ||
                ReadString(printed.RootElement,"reviewSha256") != receiptHash || ReadString(printed.RootElement,"sourceSha256") != result.ReportSha256 ||
                ReadString(printed.RootElement,"status") != status)
                throw new InvalidDataException("同帧离线结果与原报告、绘制顺序或协议不符。");
            string[] names = ["01-multiply.exr", "02-add.exr"];
            if (status == "group_layers")
            {
                var outputs = root.GetProperty("outputSha256");
                var controls = root.GetProperty("perDrawControls");
                var original = root.GetProperty("original");
                if (ReadString(original, "status") != "exact_sequential_rgba16f" || ReadInt(original, "outlierPixels") != 0 ||
                    ReadInt(original, "originalVerifiedDraws") != result.Draws.Length ||
                    ReadString(controls, "status") != "verified_tested_draws" || ReadInt(controls, "verifiedCount") != result.Draws.Length ||
                    ReadString(root.GetProperty("wholeGroupHeldOut"), "status") != "not_measured" ||
                    outputs.ValueKind != JsonValueKind.Object || outputs.EnumerateObject().Count() != names.Length)
                    throw new InvalidDataException("组内的原底、逐笔换底或 EXR 验证记录不符。");
                foreach (var name in names)
                {
                    using var stream = File.OpenRead(Path.Combine(folder, name));
                    if (stream.Length == 0 || ReadString(outputs,name) != Convert.ToHexStringLower(SHA256.HashData(stream)))
                        throw new InvalidDataException("同帧图层与已记录的内容摘要不符。");
                }
            }
            else if (names.Any(name => File.Exists(Path.Combine(folder, name))))
                throw new InvalidDataException("未通过核对的同帧目录含有输出图层。");
            return result with { Offline = new(status, reason, Path.GetFileName(folder), receiptHash) };
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException or InvalidDataException or
            JsonException or KeyNotFoundException or TimeoutException or FormatException or System.ComponentModel.Win32Exception)
        {
            token.ThrowIfCancellationRequested();
            return result with { Offline = new("failed", ex.Message, Directory.Exists(folder) ? Path.GetFileName(folder) : null) };
        }
    }

    internal static bool HasWitnessCoverage(JsonElement frame, JsonElement row)
    {
        if (ReadInt(frame, "deferredDrawsObserved") != 0) return false;
        int ordinal = 0;
        foreach (var entry in frame.GetProperty("events").EnumerateArray())
        {
            ordinal++;
            if (ReadInt(entry, "drawOrdinal") != ordinal || ReadInt(entry, "sequence") != ordinal) return false;
        }
        var cap = row.GetProperty("pixelCapture");
        return ReadInt(cap, "viewFormat") == 10 && ReadInt(cap,"sampleCount") == 1 &&
            row.GetProperty("identity").GetProperty("renderTargets").EnumerateArray().Any(t =>
                ReadInt(t,"slot") == 0 && ReadInt(t,"firstMip") == 0 && ReadInt(t,"firstSlice") == 0 &&
                t.TryGetProperty("viewId", out var view) && cap.TryGetProperty("identityViewId", out var capturedView) &&
                t.TryGetProperty("resourceId", out var resource) && cap.TryGetProperty("identityResourceId", out var capturedResource) &&
                JsonElement.DeepEquals(view, capturedView) && JsonElement.DeepEquals(resource, capturedResource));
    }

    internal static Dictionary<string, int[]> ObservedPositions(JsonElement frame, PresetPixelWitness.Candidate[] candidates)
    {
        var eligible = candidates.SelectMany(c => c.MultiKeys).ToHashSet();
        return frame.GetProperty("events").EnumerateArray().Select(r => (Key: ReadString(r, "multiDrawKey"), Ordinal: ReadInt(r, "drawOrdinal")))
            .Where(row => row.Key != null && eligible.Contains(row.Key)).GroupBy(row => row.Key!)
            .ToDictionary(g => g.Key, g => g.Select(row => row.Ordinal).ToArray());
    }

    internal static bool CompletePositions(JsonElement frame)
    {
        if (!PresetDrawIdentity.HasCompleteCoverage(frame) || ReadInt(frame,"deferredDrawsObserved") != 0 ||
            ReadInt(frame,"detailRowsDropped") != 0) return false;
        var rows = frame.GetProperty("events");
        int ordinal = 0;
        return ReadInt(frame,"drawCount") + ReadInt(frame,"drawIndexedCount") == rows.GetArrayLength() &&
            rows.EnumerateArray().All(row => ReadInt(row,"drawOrdinal") == ++ordinal && ReadInt(row,"sequence") == ordinal);
    }

    internal static List<Dictionary<string,int[]>> ReadPlayingPositions(JsonElement comparison, FanProbeSession session,
        string sessionId, PresetPixelWitness.Candidate[] candidates)
    {
        var result = new List<Dictionary<string,int[]>>();
        if (candidates.Count(c => c.MultiKeys.Length != 0) < 2) return result;
        foreach (var item in comparison.GetProperty("playing").EnumerateArray())
        {
            int shot = ReadInt(item, "shotNumber");
            string expected = session.Stem + (shot == 1 ? "" : $"-shot-{shot}") + ".json";
            if (shot < 1 || ReadString(item, "report") != expected) continue;
            try
            {
                using var doc = JsonDocument.Parse(ReadFile(Path.Combine(session.Directory, expected), 32 * 1024 * 1024));
                var frame = doc.RootElement;
                if (MatchesSession(frame, session, shot) && PresetDrawIdentity.HasVersion(frame) &&
                    PresetDrawIdentity.ReadSession(frame) == sessionId && ReadInt(frame,"present") == ReadInt(item,"present") &&
                    CompletePositions(frame)) result.Add(ObservedPositions(frame, candidates));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or
                InvalidOperationException or KeyNotFoundException or InvalidDataException) { }
        }
        return result;
    }

    // These outputs form part of the native key itself. The same key cannot become
    // group-compatible on another frame. Dynamic UAV/SO bindings remain checked at capture.
    internal static bool SupportsGroupOutputs(JsonElement identity)
    {
        if (identity.ValueKind != JsonValueKind.Object ||
            !identity.TryGetProperty("mayWriteDepthOrStencil", out var writes) || writes.ValueKind != JsonValueKind.False ||
            !identity.TryGetProperty("renderTargets", out var targets) || targets.ValueKind != JsonValueKind.Array ||
            targets.GetArrayLength() != 1) return false;
        return targets[0].ValueKind == JsonValueKind.Object && targets[0].TryGetProperty("binding", out var binding) &&
            ReadInt(binding,"slot") == 0;
    }

    // Prefer a subset observed side by side to a larger set separated by unrelated draws.
    internal static Witness[] Choose(Witness[] witnessed, IReadOnlyList<Dictionary<string, int[]>> positions)
    {
        var unique = witnessed.GroupBy(w => w.Key).Where(g => g.Count() == 1).Select(g => g.First()).ToArray();
        if (unique.Length < 2) return [];
        var plans = new List<Witness[]>();
        for (int a = 0; a < unique.Length; a++)
            for (int b = a + 1; b < unique.Length; b++)
            {
                if (unique[a].Family == unique[b].Family) continue;
                plans.Add([unique[a], unique[b]]);
                for (int c = b + 1; c < unique.Length; c++)
                    if (unique[c].Family != unique[a].Family && unique[c].Family != unique[b].Family)
                        plans.Add([unique[a], unique[b], unique[c]]);
            }
        return plans.Select(plan =>
        {
            int contiguous = 0, together = 0;
            foreach (var frame in positions)
            {
                if (!plan.All(w => frame.ContainsKey(w.Key))) continue;
                var ordinals = plan.SelectMany(w => frame[w.Key]).ToArray();
                if (ordinals.Length > 4) continue;
                together++;
                if (ordinals.Max() - ordinals.Min() + 1 == ordinals.Length) contiguous++;
            }
            return (plan, contiguous, together);
        }).Where(v => v.together != 0).OrderByDescending(v => v.contiguous > 0)
          .ThenByDescending(v => v.plan.Length).ThenByDescending(v => v.contiguous).ThenByDescending(v => v.together)
          .Select(v => v.plan).FirstOrDefault() ?? [];
    }

    internal static async Task<Result> CaptureAsync(FanProbeSession session, string sessionId, int previousShot, int previousPresent,
        Witness[] witnesses, IReadOnlyList<Dictionary<string, int[]>> occupied, PresetPixelWitness.Candidate[] candidates,
        Action? onArm, CancellationToken token)
    {
        var compatible = witnesses.Where(w => SupportsGroupOutputs(candidates[w.Family - 1].Identity)).ToArray();
        if (witnesses.Select(w => w.Family).Distinct().Count() >= 2 && compatible.Select(w => w.Family).Distinct().Count() < 2)
            return new("incompatible_group_outputs", "已核对的绘制组中，可仅写入 RT0 的组数不足两组。", compatible);
        var plan = Choose(compatible, occupied);
        if (plan.Length == 0) return compatible.GroupBy(w => w.Key).Where(g => g.Count() == 1)
            .Select(g => g.First().Family).Distinct().Count() >= 2
            ? new("not_seen_together", "完整采样中未见这些标识同帧出现，或同帧出现超过四笔。", plan)
            : new("insufficient_keys", "至少需要两组具有不同标识且实际改变 RGB 的绘制。", plan);
        string? path = null, digest = null;
        try
        {
            string? captured = await PresetFrameSampler.CaptureMultiAsync(session, plan.Select(w => w.Key).ToArray(), previousShot,
                previousPresent, armed => { path = armed; onArm?.Invoke(); }, token).ConfigureAwait(false);
            if (captured == null) return new("unsupported", "当前扩展未提供兼容的同帧多组取样能力。", plan);
            byte[] bytes = ReadFile(captured, 32 * 1024 * 1024);
            digest = Convert.ToHexStringLower(SHA256.HashData(bytes));
            using var json = JsonDocument.Parse(bytes);
            return Check(captured, digest, json.RootElement, sessionId, plan, candidates);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException or
            KeyNotFoundException or InvalidDataException or TimeoutException or FormatException or OverflowException or IndexOutOfRangeException)
        {
            token.ThrowIfCancellationRequested();
            return new("incomplete", ex.Message, plan, path, digest);
        }
    }

    internal static Result Check(string path, string digest, JsonElement frame, string sessionId, Witness[] plan,
        IReadOnlyList<PresetPixelWitness.Candidate> families)
    {
        var multi = frame.GetProperty("drawMulti");
        string? status = ReadString(multi, "status");
        int present = ReadInt(frame, "present");
        bool packet = ReadFlag(multi, "packetRequested");
        if (PresetDrawIdentity.ReadSession(frame) != sessionId || ReadInt(frame, "drawIdentityVersion") != PresetDrawIdentity.Version ||
            ReadString(frame, "pixelCaptureMode") != PresetFrameSampler.MultiMode || ReadInt(multi, "version") != 1 ||
            !multi.GetProperty("requestedKeys").EnumerateArray().Select(k => k.GetString()).SequenceEqual(plan.Select(w => w.Key)) ||
            multi.GetProperty("transferVerified").ValueKind != JsonValueKind.False ||
            ReadInt(multi, "maxPairs") != 4 || ReadInt(multi, "maxPacketBytesPerDraw") != 8 * 1024 * 1024 || string.IsNullOrEmpty(status))
            throw new InvalidDataException("同帧报告的会话、协议或绘制标识与本轮不符。");
        if (status != "contiguous_evidence")
        {
            string reason = status switch
            {
                "requested_key_absent" => "本帧缺少选中的绘制",
                "frame_coverage_incomplete" => "这一帧的绘制记录不完整",
                "match_budget_exceeded" => "同一帧命中超过 4 笔",
                "selected_pair_unavailable" => "至少一笔缺少前后像素",
                "rt0_mismatch" => "各笔的写入目标或取样区域不同",
                "intervening_direct_draw" => "中间插入了其他绘制",
                "intervening_resource_command" => "中间出现了资源操作",
                "rt0_plane_discontinuity" => "相邻绘制的前后像素没有衔接",
                "unsafe_pipeline_outputs" => "同时写入了其他目标或深度等数据",
                "private_packet_unavailable" => "未取得所有绘制的冻结包",
                _ => status,
            };
            return new(status, reason, plan, path, digest, present, PacketRequested: packet);
        }
        var expected = plan.ToDictionary(w => w.Key);
        var rows = frame.GetProperty("events");
        int[] selected = multi.GetProperty("selectedOrdinals").EnumerateArray().Select(v => v.GetInt32()).ToArray();
        var found = new List<int>();
        int sequence = 0;
        foreach (var row in rows.EnumerateArray())
        {
            sequence++;
            if (ReadInt(row, "sequence") != sequence || ReadInt(row, "drawOrdinal") != sequence)
                throw new InvalidDataException("同帧绘制序号记录有缺失。");
            bool selectedKey = ReadString(row, "multiDrawKey") is string k && expected.ContainsKey(k);
            if (selectedKey != row.TryGetProperty("pixelCapture", out _))
                throw new InvalidDataException("同帧实际有像素的绘制与选中的标识不符。");
            if (selectedKey) found.Add(sequence);
        }
        if (!PresetDrawIdentity.HasCompleteCoverage(frame) || ReadInt(frame, "deferredDrawsObserved") != 0 ||
            ReadInt(frame, "detailRowsDropped") != 0 || sequence > 8192 || sequence != (long)ReadInt(frame, "drawCount") + ReadInt(frame, "drawIndexedCount") ||
            !ReadFlag(multi, "completeDirectCoverage") || !ReadFlag(multi, "allKeysObserved") || !ReadFlag(multi, "adjacentDirectOrdinals") ||
            !ReadFlag(multi, "sameRt0AndCrop") || !ReadFlag(multi, "afterBeforeHashChain") ||
            multi.GetProperty("observedCommandBetweenMatches").ValueKind != JsonValueKind.False || packet && !ReadFlag(multi, "allPrivatePacketsCaptured") ||
            selected.Length < plan.Length || selected.Length > 4 || selected.Length != ReadInt(multi, "matchCount") || !selected.SequenceEqual(found) ||
            selected[^1] - selected[0] + 1 != selected.Length)
            throw new InvalidDataException("同帧记录未覆盖全部目标或绘制之间出现了其他操作。");
        var draws = new List<Draw>();
        string? previousAfter = null;
        JsonElement first = default;
        foreach (int ordinal in selected)
        {
            var row = rows[ordinal - 1];
            var w = expected[ReadString(row, "multiDrawKey")!];
            var candidate = families[w.Family - 1];
            var cap = row.GetProperty("pixelCapture");
            var target = row.GetProperty("identity").GetProperty("renderTargets").EnumerateArray().Single(t => ReadInt(t, "slot") == 0);
            int width = ReadInt(cap, "width"), height = ReadInt(cap, "height");
            if (ReadInt(row, "elementCount") != w.ElementCount || !candidate.MultiKeys.Contains(w.Key) || PresetPixelWitness.MatchRow(row, [candidate]) == null ||
                ReadString(cap, "captureRule") != "bounded_matching_session_keys" || ReadString(cap, "status") != "captured" ||
                !ReadFlag(cap, "forwarded") || ReadInt(cap, "rtIndex") != 0 || ReadInt(cap, "viewFormat") != 10 || ReadInt(cap, "sampleCount") != 1 ||
                width is < 1 or > 512 || height is < 1 or > 512 || ReadString(cap, "layout") != "rgba16f" || ReadInt(cap, "rowBytes") != width * 8 ||
                target.GetProperty("viewId").GetUInt64() == 0 || target.GetProperty("resourceId").GetUInt64() == 0 ||
                ReadInt(target, "firstMip") != 0 || ReadInt(target, "firstSlice") != 0 ||
                !JsonElement.DeepEquals(cap.GetProperty("identityViewId"), target.GetProperty("viewId")) ||
                !JsonElement.DeepEquals(cap.GetProperty("identityResourceId"), target.GetProperty("resourceId")))
                throw new InvalidDataException("同帧目标的绘制身份、状态或实际写入目标与单笔见证不符。");
            if (first.ValueKind == JsonValueKind.Undefined) first = cap;
            else if (previousAfter != ReadString(cap, "beforeSha256") ||
                !new[] {"identityViewId", "identityResourceId", "targetWidth", "targetHeight", "x", "y", "width", "height", "resourceFormat"}
                    .All(name => JsonElement.DeepEquals(first.GetProperty(name), cap.GetProperty(name))))
                throw new InvalidDataException("同帧相邻像素或采样区域无法衔接。");
            previousAfter = ReadString(cap, "afterSha256");
            int changed = PresetPixelWitness.CountNativeRgbChanges(path, frame, ordinal, verifyDigest: true);
            draws.Add(new(ordinal, w.Key, w.Family, changed));
        }
        if (draws.Where(d => d.ChangedRgb > 0).Select(d => d.Key).Distinct().Count() != plan.Length)
            return new("group_rgb_unconfirmed", "同帧样本中至少一组未观察到有限 RGB 数值变化。", plan, path, digest, present, draws.ToArray(), packet);
        return new("contiguous_evidence", "已核对本次采集覆盖的命令和中央 FP16 像素。", plan, path, digest, present, draws.ToArray(), packet);
    }
}
