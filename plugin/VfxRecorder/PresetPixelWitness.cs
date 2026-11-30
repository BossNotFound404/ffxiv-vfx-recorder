using System.Text.Json;
using System.Security.Cryptography;
using System.Text.Json.Serialization;
using RoundTableStudio;
using static RoundTableStudio.FanSequenceBridge;

namespace VfxRecorder;

// Ordinals only suggest when to sample. Match the actual row against an identity from this session.
internal static class PresetPixelWitness
{
    private const int AttemptLimit = 8;
    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
    internal sealed record Candidate(JsonElement State, JsonElement Identity, int[] Ordinals, int[] Counts, string[] Keys)
    {
        internal string[] MultiKeys { get; init; } = [];
    }
    private sealed class Family(int number, Candidate candidate)
    {
        [JsonIgnore] public Candidate Candidate => candidate;
        public int Number => number;
        public JsonElement Identity => candidate.Identity;
        public int Requested { get; set; }
        public int ChangedSamples { get; set; }
        public SavedDrawReview? Original { get; set; }
        public string? OriginalFolder => Original == null ? null : Path.GetFileName(Original.Folder);
        public string? OriginalError { get; set; }
        public string NativePacket { get; set; } = "no_matched_sample";
        public FrozenDrawControls.Source? FrozenSource { get; set; }
        public FrozenDrawControls.Result Frozen { get; set; } = new("not_tested");
        public List<SamePresentGroup.Witness> MultiWitnesses { get; } = [];
        public SamePresentGroup.Witness? MultiWitness => MultiWitnesses.FirstOrDefault();
        // The original-background helper may reject this additive equation on every retry.
        // Once its RGB and multi key are observed, move on to the other families.
        internal bool NeedsAnotherPair => Original?.Status != "complete" &&
            !(Original?.Status == "unsupported" && MultiWitness is { ChangedRgb: > 0 } &&
              ReadInt(candidate.State, "srcBlend") == 2 && ReadInt(candidate.State, "dstBlend") == 2 &&
              ReadInt(candidate.State, "srcAlphaBlend") == 1 && ReadInt(candidate.State, "dstAlphaBlend") == 2);
    }

    internal static Candidate[] Candidates(JsonElement comparison)
    {
        if (ReadString(comparison, "schema") != PresetDrawComparison.Schema ||
            ReadString(comparison, "comparisonMode") != "object_identity" ||
            ReadString(comparison, "status") != "candidate_evidence") return [];
        var eligible = new List<Candidate>();
        var groups = comparison.TryGetProperty("pixelCandidates", out var pixels) ? pixels : comparison.GetProperty("candidates");
        foreach (var group in groups.EnumerateArray())
        {
            var state = group.GetProperty("state");
            var id = group.GetProperty("drawIdentity");
            var multiKeys = ReadKeys(group, "multiDrawKeys");
            bool over = ReadInt(state, "srcBlend") == 5 && ReadInt(state, "dstBlend") == 6 &&
                ReadInt(state, "srcAlphaBlend") is 1 or 2 && ReadInt(state, "dstAlphaBlend") == 6;
            bool additive = multiKeys.Length != 0 && ReadInt(state, "srcBlend") == 2 && ReadInt(state, "dstBlend") == 2 &&
                ReadInt(state, "srcAlphaBlend") == 1 && ReadInt(state, "dstAlphaBlend") == 2;
            if (ReadInt(group, "emptyMaximum") != 0 || ReadInt(group, "unchangedPlayingMaximum") != 0 ||
                !ReadFlag(id, "mayWriteColor") || ReadFlag(id, "predicated") ||
                ReadInt(state, "writeMask") != 15 || !ReadFlag(state, "blendEnabled") ||
                (!over && !additive) || ReadInt(state, "blendOp") != 1 || ReadInt(state, "alphaBlendOp") != 1 ||
                ReadInt(state, "boundPsViews") > 16) continue;
            var hits = group.GetProperty("changedShots").EnumerateArray().ToArray();
            if (hits.Select(h => ReadInt(h, "shotNumber")).Distinct().Count() < 2) continue;
            var ranks = hits.Select(h => ReadInt(h, "firstSequence")).Where(n => n is > 0 and <= 8192)
                .GroupBy(n => n).OrderByDescending(g => g.Count()).Select(g => g.Key).ToArray();
            int[] counts = group.TryGetProperty("elementCounts", out var variants) && variants.ValueKind == JsonValueKind.Array
                ? variants.EnumerateArray().Select(v => v.GetInt32()).ToArray() : [ReadInt(state, "elementCount")];
            if (ranks.Length > 0 && counts.Length is > 0 and <= 64)
                eligible.Add(new(state.Clone(), id.Clone(), ranks, counts, ReadKeys(group, "drawKeys")) { MultiKeys = multiKeys });
        }
        return eligible.ToArray();
    }

    private static string[] ReadKeys(JsonElement group, string field) =>
        group.TryGetProperty(field, out var selectors) && selectors.ValueKind == JsonValueKind.Array
            ? selectors.EnumerateArray().Where(v => v.ValueKind == JsonValueKind.String && PresetFrameSampler.IsDrawKey(v.GetString()))
                .Select(v => v.GetString()!).Where(k => k != "0000000000000000").Distinct().Take(8).ToArray() : [];

    internal static bool Matches(JsonElement frame, IReadOnlyList<Candidate> candidates, string sessionId, int ordinal) =>
        FindMatch(frame, candidates, sessionId, ordinal, null) != null;

    internal static Candidate? FindMatch(JsonElement frame, IReadOnlyList<Candidate> candidates, string sessionId, int ordinal, string? key,
        bool conditional = false)
    {
        if (ReadString(frame, "pixelCaptureMode") != PresetFrameSampler.PairMode ||
            ReadInt(frame, "drawIdentityVersion") != PresetDrawIdentity.Version ||
            PresetDrawIdentity.ReadSession(frame) != sessionId || !PresetDrawIdentity.HasCompleteCoverage(frame) ||
            ReadInt(frame, "detailRowsDropped") != 0 || !frame.TryGetProperty("drawPair", out var pair) ||
            ReadString(pair, "status") != "captured" || (key == null ? ReadInt(pair, "requestedOrdinal") != ordinal || ReadString(pair, "requestedKey") != null :
                !PresetFrameSampler.IsDrawKey(key) || ReadString(pair, "requestedKey") != key || ReadInt(pair, "matchedOrdinal") != ordinal ||
                !pair.TryGetProperty("requestedOrdinal", out var asked) || asked.ValueKind != JsonValueKind.Null) ||
            ReadInt(pair, "directDrawOrdinalCaptured") != ordinal ||
            !ReadFlag(pair, "ordinalObserved") || !ReadFlag(pair, "selectionComplete") || !ReadFlag(pair, "rt0MatchesEvent")) return null;
        var rows = frame.GetProperty("events");
        if (ordinal <= 0 || ordinal > rows.GetArrayLength()) return null;
        if (key != null)
        {
            var matching = rows.EnumerateArray().Where(r => ReadString(r, conditional ? "multiDrawKey" : "drawKey") == key).ToArray();
            if (matching.Length == 0 || ReadInt(pair, "keyMatchCount") != matching.Length ||
                ReadInt(matching[0], "drawOrdinal") != ordinal) return null;
        }
        var row = rows[ordinal - 1];
        if (ReadInt(row, "sequence") != ordinal || ReadInt(row, "drawOrdinal") != ordinal ||
            !row.TryGetProperty("pixelCapture", out var pixels) || ReadString(pixels, "status") != "captured" ||
            !ReadFlag(pixels, "forwarded") || ReadInt(pixels, "rtIndex") != 0 || ReadInt(pixels, "rgbByteChangedPixels") <= 0 ||
            key != null && (ReadString(row, conditional ? "multiDrawKey" : "drawKey") != key || ReadString(pixels, "captureRule") != "first_matching_session_draw_key")) return null;
        return MatchRow(row, candidates.Where(c => key == null || (conditional ? c.MultiKeys : c.Keys).Contains(key)));
    }

    internal static Candidate? MatchRow(JsonElement row, IEnumerable<Candidate> candidates)
    {
        var actual = new PresetDrawIdentity.Catalog().Read(row, ReadInt(row, "boundPsViews"), ReadInt(row, "writeMask"));
        var identity = JsonSerializer.SerializeToElement(actual.ToReport(), Json);
        return candidates.FirstOrDefault(c => c.Counts.Contains(ReadInt(row, "elementCount")) && JsonElement.DeepEquals(c.Identity, identity) &&
            c.State.EnumerateObject().All(p => p.Name == "elementCount" ||
                row.TryGetProperty(p.Name, out var value) && JsonElement.DeepEquals(p.Value, value)));
    }

    internal static async Task<string> TryReviewAsync(FanProbeSession session, string comparisonPath, FileInfo assembly,
        Action<int> progress, CancellationToken token, Func<Task>? finishSampling = null, Action? onMultiArm = null,
        Action<PresetBurst.Plan>? onBurstAvailable = null, Action? onConditionalArm = null, Action? onStencilArm = null)
    {
        using var json = JsonDocument.Parse(ReadFile(comparisonPath, 1024 * 1024));
        var comparison = json.RootElement;
        var candidates = Candidates(comparison);
        if (candidates.Length == 0) return "";
        string? sessionId = PresetDrawIdentity.ReadSession(comparison);
        if (sessionId == null || ReadString(comparison, "session") != session.Stem) return "";
        var last = comparison.GetProperty("playing").EnumerateArray().Last();
        int previousShot = ReadInt(last, "shotNumber"), previousPresent = ReadInt(last, "present");
        var families = candidates.Select((c, i) => new Family(i + 1, c)).ToArray();
        string parent = Path.GetDirectoryName(comparisonPath)!;
        var tools = FrozenDrawControls.Find(assembly);
        bool pairUnavailable = false;
        bool conditionalSupported = false;
        bool stencilSupported = false;
        var attempts = new List<object>();
        var occupied = SamePresentGroup.ReadPlayingPositions(comparison, session, sessionId, candidates);
        for (int attempt = 0; attempt < AttemptLimit; ++attempt)
        {
            var family = families.Where(f => f.NeedsAnotherPair).MinBy(f => f.Requested);
            if (family == null) break;
            progress(attempt + 1);
            var choice = family.Candidate;
            int rank = family.Requested++;
            int requestedOrdinal = choice.Ordinals[rank % choice.Ordinals.Length];
            string? requestedKey = choice.Keys.Length == 0 ? null : choice.Keys[rank % choice.Keys.Length];
            if (attempt > 0) await Task.Delay(Random.Shared.Next(100, 480), token).ConfigureAwait(false);
            string? path = await PresetFrameSampler.CapturePairAsync(session, requestedOrdinal, previousShot, token, tools != null, requestedKey,
                n => { conditionalSupported = FrozenInputsDiagnostic.Supported(n); stencilSupported = FrozenInputsDiagnostic.Supported(n,true); })
                .ConfigureAwait(false);
            if (path == null) { pairUnavailable = true; break; }
            byte[] reportBytes = ReadFile(path, 32 * 1024 * 1024);
            using var capture = JsonDocument.Parse(reportBytes);
            var frame = capture.RootElement;
            int present = ReadInt(frame, "present"), shot = ReadInt(frame, "sessionShot");
            if (shot <= previousShot || present <= previousPresent || PresetDrawIdentity.ReadSession(frame) != sessionId)
                throw new InvalidDataException("单笔样本与前面的采样会话或帧顺序不一致。");
            previousShot = shot;
            previousPresent = present;
            if (SamePresentGroup.CompletePositions(frame)) occupied.Add(SamePresentGroup.ObservedPositions(frame, candidates));
            var pair = frame.GetProperty("drawPair");
            string? key = ReadString(pair, "requestedKey");
            int ordinal = key == null ? requestedOrdinal : ReadInt(pair, "directDrawOrdinalCaptured");
            var match = FindMatch(frame, candidates, sessionId, ordinal, key);
            var observed = match == null ? null : families.First(f => f.Candidate == match);
            int changed = 0;
            if (observed != null)
            {
                try { changed = CountNativeRgbChanges(path, frame, ordinal); }
                catch (Exception e) when (IsReviewError(e)) { observed.OriginalError = e.Message; }
            }
            attempts.Add(new
            {
                shot,
                present,
                planned = family.Number,
                observed = observed?.Number,
                key,
                ordinal,
                changed,
                nativeStatus = ReadString(pair, "status")
            });
            if (observed == null || changed == 0) continue;
            observed.ChangedSamples++;
            var row = frame.GetProperty("events")[ordinal - 1];
            string sourceHash = Convert.ToHexString(SHA256.HashData(reportBytes));
            string? multiKey = ReadString(row, "multiDrawKey");
            if (multiKey != null && observed.Candidate.MultiKeys.Contains(multiKey) && SamePresentGroup.HasWitnessCoverage(frame, row))
            {
                if (!observed.MultiWitnesses.Any(w => w.Key == multiKey))
                    observed.MultiWitnesses.Add(new(observed.Number, multiKey, ReadInt(row, "elementCount"), path, sourceHash, ordinal, changed)
                        { StencilDiagnosticEligible = FrozenInputsDiagnostic.IsStencilWitness(row) });
            }
            var frozen = FrozenDrawControls.ReadPacket(path, sourceHash, frame, ordinal, out var native);
            if (observed.FrozenSource == null) { observed.NativePacket = native; observed.FrozenSource = frozen; }
            if (observed.Original?.Status == "complete") continue;
            SavedDrawReview result;
            try { result = await SavedDrawReview.RunAsync(assembly, path, token, parent).ConfigureAwait(false); }
            catch (Exception e) when (IsReviewError(e)) { observed.OriginalError = e.Message; continue; }
            var prior = observed.Original;
            if (prior == null || result.Status == "complete" || result.Status == "partial" &&
                (prior.Status != "partial" || (long)result.ValidPixels * prior.TotalPixels > (long)prior.ValidPixels * result.TotalPixels))
                observed.Original = result;
        }
        var witnessed = families.SelectMany(f => f.MultiWitnesses).ToArray();
        var stencilChoice = stencilSupported ? witnessed.FirstOrDefault(w => w.StencilDiagnosticEligible) : null;
        var ordinary = stencilChoice == null ? witnessed : witnessed.Where(w => !w.StencilDiagnosticEligible &&
            w.Family != stencilChoice.Family && SamePresentGroup.SupportsGroupOutputs(candidates[w.Family-1].Identity)).ToArray();
        var selection = FrozenInputsDiagnostic.Choose(ordinary, candidates, families.Where(f => f.FrozenSource != null).Select(f => f.Number));
        var diagnostic = await FrozenInputsDiagnostic.CollectAsync(conditionalSupported, session, sessionId, selection, candidates,
            previousShot, previousPresent, onConditionalArm, token).ConfigureAwait(false);
        previousShot = Math.Max(previousShot, diagnostic.Shot);
        previousPresent = Math.Max(previousPresent, diagnostic.Present);
        var stencil = await FrozenInputsDiagnostic.CollectAsync(stencilSupported, session, sessionId, stencilChoice, candidates,
            previousShot, previousPresent, onStencilArm, token, true).ConfigureAwait(false);
        previousShot = Math.Max(previousShot, stencil.Shot);
        previousPresent = Math.Max(previousPresent, stencil.Present);
        var samePresent = await SamePresentGroup.CaptureAsync(session, sessionId, previousShot, previousPresent,
            witnessed, occupied, candidates, onMultiArm, token).ConfigureAwait(false);
        if (finishSampling != null) await finishSampling().ConfigureAwait(false);
        diagnostic = await FrozenInputsDiagnostic.ReviewAsync(diagnostic, assembly, parent, token).ConfigureAwait(false);
        stencil = await FrozenInputsDiagnostic.ReviewAsync(stencil, assembly, parent, token).ConfigureAwait(false);
        samePresent = await SamePresentGroup.ReviewAsync(samePresent, assembly, parent, token).ConfigureAwait(false);
        if (onBurstAvailable != null && samePresent is {Status: "contiguous_evidence", Offline.Status: "group_layers", Path: not null} &&
            FrozenDrawControls.Find(assembly,"samePresentGroupSequenceV1") != null)
        {
            try
            {
                var source = ReadFile(samePresent.Path, 32 * 1024 * 1024);
                using var frame = JsonDocument.Parse(source);
                int shot = ReadInt(frame.RootElement,"sessionShot");
                var next = await PresetFrameSampler.WaitForShotAsync(session, shot, token).ConfigureAwait(false);
                if (ReadReady(session) is { } ready && ready.Request == next.Request && PresetBurst.Supported(ready.Notice) &&
                    shot > previousShot && Convert.ToHexStringLower(SHA256.HashData(source)) == samePresent.ReportSha256)
                    onBurstAvailable(new(sessionId, samePresent.Requested, candidates, shot, samePresent.Present));
            }
            catch (Exception e) when (IsReviewError(e)) { token.ThrowIfCancellationRequested(); }
        }
        if (tools != null)
            foreach (var family in families.Where(f => f.FrozenSource != null).Take(3))
            {
                try { family.Frozen = await tools.VerifyAsync(family.FrozenSource!, parent, token).ConfigureAwait(false); }
                catch (Exception e) when (IsReviewError(e))
                { family.Frozen = new("failed", Detail: e.Message); }
            }
        token.ThrowIfCancellationRequested();
        var findings = new
        {
            schema = "preset-pixel-witness-families-v1",
            comparisonSha256 = Convert.ToHexString(SHA256.HashData(ReadFile(comparisonPath, 1024 * 1024))),
            sessionId,
            pairUnavailable,
            frozenToolAvailable = tools != null,
            attempts,
            families,
            conditional = diagnostic,
            stencil,
            samePresent,
            scope = "One changed RT0 draw per represented family. Frozen controls use tested backgrounds at destination alpha 1 and the recorded draw inputs."
        };
        string tmp = Path.Combine(parent, Guid.NewGuid().ToString("N") + ".tmp");
        try { File.WriteAllBytes(tmp, JsonSerializer.SerializeToUtf8Bytes(findings, Json)); File.Move(tmp, Path.Combine(parent, "pixel-families.json")); }
        finally { File.Delete(tmp); }
        int hit = families.Count(f => f.ChangedSamples > 0), full = families.Count(f => f.Original?.Status == "complete");
        int partial = families.Count(f => f.Original?.Status == "partial");
        int verified = families.Count(f => f.Frozen.Status == "verified_tested_frozen_rgb");
        int rejected = families.Count(f => f.Frozen.Status == "not_verified"), failed = families.Count(f => f.Frozen.Status == "failed");
        string frozenSummary = tools == null ? "当前整理工具仅支持原底检查。" :
            verified + rejected + failed == 0 ? "本轮没有可作冻结换底对照的数据包。" :
            $"冻结输入换底对照通过 {verified} 组，未通过 {rejected} 组，未完成 {failed} 组。";
        var exported = families.FirstOrDefault(family => family.Frozen.HasExrLayers);
        if (exported != null)
            frozenSummary += $"第 {exported.Number} 组的换底图层在 {exported.Frozen.Folder} 目录中，文件名为 01-multiply.exr 和 02-add.exr。";
        return pairUnavailable && hit == 0 ? "当前扩展未提供单笔像素取样，已保存空场与播放对照。" :
            hit == 0 ? $"本轮 {attempts.Count} 次单笔取样未命中有 RGB 变化的候选。已保存空场与播放对照。" :
            $"命中 {hit}/{families.Length} 组实际改变 RGB 的候选。{diagnostic.Summary}{stencil.Summary}从前后像素计算单笔图层，完整 {full} 组（EXR），部分 {partial} 组。{frozenSummary}{samePresent.Summary}各组结果见 pixel-families.json。";
    }

    private static bool IsReviewError(Exception e) => e is IOException or InvalidDataException or JsonException or KeyNotFoundException or
        InvalidOperationException or UnauthorizedAccessException or System.ComponentModel.Win32Exception or TimeoutException;

    // These optional samples use the native probe's RGBA16F crop and canonical sidecar names.
    // Compare numeric RGB so a changed alpha byte or opposite signs on zero cannot qualify a draw.
    internal static int CountNativeRgbChanges(string path, JsonElement frame, int ordinal, bool verifyDigest = false)
    {
        var cap = frame.GetProperty("events")[ordinal - 1].GetProperty("pixelCapture");
        int width = ReadInt(cap, "width"), height = ReadInt(cap, "height");
        if (ReadString(cap, "layout") != "rgba16f" || width is < 1 or > 512 || height is < 1 or > 512) return 0;
        int size = width * height * 8;
        byte[] Read(string side)
        {
            string suffix = $".draw-{ordinal}.{side}.rgba16f";
            if (ReadString(cap, side + "File") != Path.GetFileName(path) + suffix) throw new InvalidDataException("单笔原生像素文件名不符。");
            var bytes = ReadFile(path + suffix, size);
            if (bytes.Length != size) throw new InvalidDataException("单笔原生像素数不符。");
            if (verifyDigest && ReadString(cap, side + "Sha256") != Convert.ToHexStringLower(SHA256.HashData(bytes)))
                throw new InvalidDataException("同帧绘制的像素内容与采集摘要不符。");
            return bytes;
        }
        var before = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, Half>(Read("before"));
        var after = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, Half>(Read("after"));
        int changed = 0;
        for (int pos = 0; pos < before.Length; pos += 4)
        {
            bool differs = false;
            for (int c = pos; c < pos + 3; c++)
            {
                if (!Half.IsFinite(before[c]) || !Half.IsFinite(after[c]))
                {
                    if (verifyDigest) throw new InvalidDataException("同帧像素包含非有限 RGB 数值。");
                    return 0;
                }
                differs |= before[c] != after[c];
            }
            if (differs) changed++;
        }
        return changed;
    }
}
