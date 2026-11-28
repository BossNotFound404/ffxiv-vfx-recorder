using System.Globalization;
using System.Text.Encodings.Web;
using System.Text.Json;
using RoundTableStudio;

namespace VfxRecorder;

internal static class PresetDrawComparison
{
    private const int Edge = 512, MaxEvents = 8192, ChannelTolerance = 2, MaxListedCandidates = 16;
    internal const string Schema = "preset-draw-comparison-v2";
    internal const string LegacySchema = "preset-draw-comparison-v1";
    private const string Scope = "比较固定机位的中心 RGB 与绘制分组频次。对象编号仅在同一采集扩展会话内有效。颜色、深度和模板是绑定及写入状态线索，实际像素贡献、逐绘制归属、透明通道和连续录制能力仍需另行验证。";
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        WriteIndented = true,
    };

    private sealed record Region(int TargetWidth, int TargetHeight, int X, int Y, int Width, int Height,
        string Layout, int ResourceFormat, int ViewFormat, bool Srgb);
    private sealed record Signature(string Type, int ElementCount, int Instances, bool BlendEnabled,
        int SrcBlend, int DstBlend, int BlendOp, int SrcAlphaBlend, int DstAlphaBlend, int AlphaBlendOp,
        int WriteMask, int BoundPsViews, bool PsSlotsReflected);
    private readonly record struct DrawGroup(Signature State, PresetDrawIdentity? Identity = null);
    private sealed class Occurrence(int sequence, string? firstKey, string? firstMultiKey)
    {
        public int Count { get; private set; } = 1;
        public int FirstSequence { get; } = sequence;
        public string? FirstKey { get; } = firstKey;
        public string? FirstMultiKey { get; } = firstMultiKey;
        public int LastSequence { get; private set; } = sequence;

        public void Add(int sequence)
        {
            Count++;
            LastSequence = sequence;
        }
    }

    private sealed record Shot(string Report, int ShotNumber, long Present, int Events,
        int PixelsDifferentFromFirstEmpty, int PixelsOutsideEmptyRange, bool VisibleChange, string DrawIdentityStatus);
    private sealed record Frame(Shot Shot, Dictionary<DrawGroup, Occurrence> Coarse,
        Dictionary<DrawGroup, Occurrence>? Identified);
    private sealed record ChangedShot(int ShotNumber, int TotalDraws, int Count, int FirstSequence, int LastSequence, string? DrawKey, string? MultiDrawKey);
    private sealed record Candidate(DrawGroup Group, int EmptyMaximum, int UnchangedPlayingMaximum,
        List<ChangedShot> ChangedShots, int PeakAdditional)
    {
        internal object ToReport(IReadOnlyList<int>? elementCounts = null, IReadOnlyList<string>? drawKeys = null, IReadOnlyList<string>? multiDrawKeys = null) => new
        {
            Group.State, elementCounts, drawKeys, multiDrawKeys, drawIdentity = Group.Identity?.ToReport(), EmptyMaximum, UnchangedPlayingMaximum,
            changedShotsAboveControls = ChangedShots.Select(hit => hit.ShotNumber), ChangedShots, PeakAdditional,
        };
    }

    internal static string Analyze(IReadOnlyList<string> empty, IReadOnlyList<string> playing, string assetPath, string outputJson)
    {
        string message;
        object report;
        string? current = null;
        try
        {
            if (empty.Count is < 2 or > 16 || playing.Count is < 2 or > 32)
                throw new InvalidDataException("需要 2–16 张空场样本和 2–32 张播放样本。");
            string directory = Path.GetDirectoryName(Path.GetFullPath(empty[0]))!;
            string? sessionStem = null;
            Region? region = null;
            byte[]? first = null, minimum = null, maximum = null;
            int previousShot = 0, pixelFloor = 0, emptyNoise = 0;
            long previousPresent = 0;
            var samples = new List<Frame>();
            var catalog = new PresetDrawIdentity.Catalog();
            string? identitySession = null, identityFailure = null;
            int identifiedSamples = 0, legacySamples = 0;
            foreach (string source in empty.Concat(playing))
            {
                string path = Path.GetFullPath(source);
                current = Path.GetFileName(path);
                if (!StringComparer.OrdinalIgnoreCase.Equals(directory, Path.GetDirectoryName(path)))
                    throw new InvalidDataException("各样本须来自同一个报告目录。");
                using var doc = JsonDocument.Parse(FanSequenceBridge.ReadFile(path, 32 * 1024 * 1024));
                var root = doc.RootElement;
                int shot = Integer(root, "sessionShot", 1);
                string stem = SessionStem(root, current, shot);
                long present = root.GetProperty("present").GetInt64();
                if ((sessionStem ??= stem) != stem || shot <= previousShot || present <= previousPresent)
                    throw new InvalidDataException("样本必须属于同一游戏会话，且镜头编号和游戏帧号均须递增。");
                previousShot = shot;
                previousPresent = present;
                string? sourceSession = PresetDrawIdentity.ReadSession(root);
                bool advertised = root.TryGetProperty("drawIdentityVersion", out _) ||
                    root.TryGetProperty("drawIdentitySession", out _) || root.TryGetProperty("drawIdentityStatus", out _) ||
                    FanSequenceBridge.ReadString(root, "pixelCaptureMode") == PresetDrawIdentity.CaptureMode;
                bool identityReady = PresetDrawIdentity.HasVersion(root) && sourceSession != null &&
                    PresetDrawIdentity.HasCompleteCoverage(root) &&
                    (identitySession ??= sourceSession) == sourceSession;
                var counts = ReadEvents(root, identityReady ? catalog : null, out int eventCount,
                    out var identified, out string? invalidIdentity);
                string identityStatus;
                if (identified != null)
                {
                    identifiedSamples++;
                    identityStatus = "complete";
                }
                else if (advertised || invalidIdentity != null)
                {
                    identityStatus = "unusable";
                    identityFailure ??= $"{current}：{invalidIdentity ?? PresetDrawIdentity.CoverageFailure(root)}";
                }
                else
                {
                    legacySamples++;
                    identityStatus = "legacy";
                }
                var color = root.GetProperty("terminalColor");
                var area = ReadRegion(root, color);
                if ((region ??= area) != area)
                    throw new InvalidDataException("画幅、中心区域或像素格式在采样中发生变化，请固定机位重新采样。");
                string suffix = ".swapchain." + area.Layout;
                if (color.GetProperty("file").GetString() != current + suffix)
                    throw new InvalidDataException("报告的像素文件名与本样本不匹配。");
                byte[] pixels = FanSequenceBridge.ReadFile(path + suffix, area.Width * area.Height * 4);
                if (pixels.Length != area.Width * area.Height * 4)
                    throw new InvalidDataException("中心画面的像素文件不完整。");
                first ??= pixels;
                minimum ??= (byte[])first.Clone();
                maximum ??= (byte[])first.Clone();
                bool baseline = samples.Count < empty.Count;
                var (different, outside, aboveFirstTolerance) = ComparePixels(pixels, first, minimum, maximum, baseline);
                if (baseline) emptyNoise = Math.Max(emptyNoise, aboveFirstTolerance);
                pixelFloor = emptyNoise + Math.Max(16, (area.Width * area.Height + 4095) / 4096);
                bool visible = !baseline && outside >= pixelFloor;
                samples.Add(new(new(current, shot, present, eventCount, different, outside, visible, identityStatus),
                    counts, identified));
            }

            // Use the same grouping for all shots. An unavailable identity is never a new object.
            bool useIdentity = identifiedSamples == samples.Count;
            bool legacyOnly = legacySamples == samples.Count;
            if (!useIdentity && !legacyOnly) identityFailure ??= "空场与播放样本的绘制身份格式不一致。";
            Dictionary<DrawGroup, Occurrence> Groups(Frame frame) => useIdentity ? frame.Identified! : frame.Coarse;
            var baseCounts = new Dictionary<DrawGroup, int>();
            var unchangedCounts = new Dictionary<DrawGroup, int>();
            var changed = samples.Where(frame => frame.Shot.VisibleChange).ToArray();
            foreach (var frame in samples.Take(empty.Count)) MergeMaximum(baseCounts, Groups(frame));
            foreach (var frame in samples.Skip(empty.Count).Where(frame => !frame.Shot.VisibleChange))
                MergeMaximum(unchangedCounts, Groups(frame));

            // A group must exceed both controls on at least two changed frames.
            var potential = new Dictionary<DrawGroup, Candidate>();
            foreach (var frame in changed)
            {
                foreach (var (key, occurrences) in Groups(frame))
                {
                    int baseline = baseCounts.GetValueOrDefault(key), unchanged = unchangedCounts.GetValueOrDefault(key);
                    int extra = occurrences.Count - Math.Max(baseline, unchanged);
                    if (extra <= 0) continue;
                    if (!potential.TryGetValue(key, out var entry))
                        entry = new Candidate(key, baseline, unchanged, [], 0);
                    entry.ChangedShots.Add(new(frame.Shot.ShotNumber, frame.Shot.Events, occurrences.Count,
                        occurrences.FirstSequence, occurrences.LastSequence, occurrences.FirstKey, occurrences.FirstMultiKey));
                    potential[key] = entry with { PeakAdditional = Math.Max(extra, entry.PeakAdditional) };
                }
            }
            var candidates = potential.Values.Where(candidate => candidate.ChangedShots.Count >= 2)
                .OrderByDescending(candidate => candidate.ChangedShots.Count)
                .ThenByDescending(candidate => candidate.PeakAdditional)
                .ThenBy(candidate => candidate.ChangedShots[0].ShotNumber)
                .ThenBy(candidate => candidate.ChangedShots[0].FirstSequence).ToList();
            bool evidence = candidates.Count > 0;
            message = $"播放中 {changed.Length}/{playing.Count} 张中心画面超过空场噪声。"
                + (evidence ? $"有 {candidates.Count} 组绘制重复增加，归属待验证。"
                            : "证据不足，未找到随画面变化重复增加的绘制组。");
            if (useIdentity)
            {
                int colorCount = candidates.Count(candidate => candidate.Group.Identity!.MayWriteColor);
                int depthOnlyCount = candidates.Count(candidate =>
                    !candidate.Group.Identity!.MayWriteColor && candidate.Group.Identity.MayWriteDepthOrStencil);
                message += evidence
                    ? $"按着色器、资源和目标区分后，{colorCount} 组可能写入颜色，{depthOnlyCount} 组只见深度或模板写入线索。"
                    : "本次按着色器、资源和目标比较。";
                if (evidence)
                {
                    var firstCandidate = candidates[0];
                    var firstHit = firstCandidate.ChangedShots[0];
                    message += $"报告首组在 {firstCandidate.ChangedShots.Count} 张变化画面中超过对照，最高多 {firstCandidate.PeakAdditional} 条。"
                        + $"可从镜头 {firstHit.ShotNumber} 的第 {firstHit.FirstSequence} 条绘制查起。";
                }
            }
            else message += legacyOnly ? "样本采用旧版绘制状态分组。"
                : $"本次采用粗粒度绘制状态分组。{identityFailure}";

            report = new
            {
                schema = Schema, assetPath, status = evidence ? "candidate_evidence" : "inconclusive", message,
                scope = Scope, sourceDirectory = directory, session = sessionStem, region, emptyCount = empty.Count,
                comparisonMode = useIdentity ? "object_identity" : legacyOnly ? "legacy_state" : "legacy_state_fallback",
                drawIdentitySession = useIdentity ? identitySession : null, identifiedSamples, identityFailure,
                playingCount = playing.Count, changedPlayingCount = changed.Length, channelTolerance = ChannelTolerance,
                maxEmptyPixelsBeyondToleranceFromFirst = emptyNoise, minimumChangedPixels = pixelFloor, candidateCount = candidates.Count,
                candidates = candidates.Take(MaxListedCandidates).Select(candidate => candidate.ToReport()),
                // Rank eligible pixel probes before the display limit. Background passes and alternate
                // particle batch sizes can otherwise crowd a repeatedly observed exact match off the list.
                pixelCandidates = candidates.Where(c => c.EmptyMaximum == 0 && c.UnchangedPlayingMaximum == 0 &&
                    c.Group.Identity is { MayWriteColor: true, Predicated: false } &&
                    c.Group.State is { WriteMask: 15, BlendEnabled: true, BlendOp: 1, AlphaBlendOp: 1, BoundPsViews: <= 16 } &&
                    (c.Group.State is { SrcBlend: 5, DstBlend: 6, SrcAlphaBlend: 1 or 2, DstAlphaBlend: 6 } ||
                     c.Group.State is { SrcBlend: 2, DstBlend: 2, SrcAlphaBlend: 1, DstAlphaBlend: 2 } &&
                     c.ChangedShots.Count(s => s.MultiDrawKey != null) >= 2))
                    .GroupBy(c => c.Group with { State = c.Group.State with { ElementCount = 0 } })
                    .Take(MaxListedCandidates)
                    .Select(family => family.First().ToReport(family.Select(c => c.Group.State.ElementCount).Take(64).ToArray(),
                        RankedKeys(family, hit => hit.DrawKey), RankedKeys(family, hit => hit.MultiDrawKey))),
                empty = samples.Take(empty.Count).Select(frame => frame.Shot),
                playing = samples.Skip(empty.Count).Select(frame => frame.Shot),
            };
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or JsonException or KeyNotFoundException
            or InvalidOperationException or FormatException or OverflowException or UnauthorizedAccessException)
        {
            message = $"证据不足，{current ?? "采样数据"}。{ex.Message}";
            report = new { schema = Schema, assetPath, status = "inconclusive", message, scope = Scope };
        }
        string destination = Path.GetFullPath(outputJson);
        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        string temp = destination + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllBytes(temp, JsonSerializer.SerializeToUtf8Bytes(report, JsonOptions));
            File.Move(temp, destination);
        }
        finally { File.Delete(temp); }
        return message;
    }

    private static string SessionStem(JsonElement root, string name, int shot)
    {
        if (FanSequenceBridge.ReadString(root, "api") != "D3D11" ||
            !StringComparer.OrdinalIgnoreCase.Equals(FanSequenceBridge.ReadString(root, "hostExecutable"), FanProbeSession.Host) ||
            FanSequenceBridge.ReadString(root, "captureMode") != "manual" ||
            FanSequenceBridge.ReadString(root, "configurationSource") != "sidecar" || root.TryGetProperty("fanCast", out _))
            throw new InvalidDataException("需要当前 DX11 客户端的手动单帧采样报告。");
        int pid = Integer(root, "processId", 1);
        string prefix = FormattableString.Invariant($"draws-{pid}-");
        string suffix = shot == 1 ? ".json" : FormattableString.Invariant($"-shot-{shot}.json");
        if (!name.StartsWith(prefix, StringComparison.Ordinal) || !name.EndsWith(suffix, StringComparison.Ordinal) ||
            name.Length <= prefix.Length + suffix.Length ||
            !long.TryParse(name.AsSpan(prefix.Length, name.Length - prefix.Length - suffix.Length),
                NumberStyles.None, CultureInfo.InvariantCulture, out long started) || started <= 0 ||
            name != prefix + started.ToString(CultureInfo.InvariantCulture) + suffix)
            throw new InvalidDataException("报告名与游戏进程、启动时间或镜头编号不匹配。");
        return name[..^suffix.Length];
    }

    private static Dictionary<DrawGroup, Occurrence> ReadEvents(JsonElement root, PresetDrawIdentity.Catalog? catalog,
        out int count, out Dictionary<DrawGroup, Occurrence>? identified, out string? invalidIdentity)
    {
        if (Integer(root, "detailRowsDropped") != 0 || Integer(root, "deferredDrawsObserved") != 0)
            throw new InvalidDataException("样本存在丢失或延迟上下文的绘制，无法完整比较。");
        var rows = root.GetProperty("events");
        count = rows.GetArrayLength();
        int direct = Integer(root, "drawCount"), indexed = Integer(root, "drawIndexedCount");
        if (count > MaxEvents || (long)direct + indexed != count)
            throw new InvalidDataException("绘制行数与报告总数不符或超出采集上限。");
        var result = new Dictionary<DrawGroup, Occurrence>();
        identified = catalog != null ? new() : null;
        invalidIdentity = null;
        int sequence = 0, indexedRows = 0;
        foreach (var row in rows.EnumerateArray())
        {
            string? type = FanSequenceBridge.ReadString(row, "type");
            if (type is not ("draw" or "draw_indexed") || Integer(row, "sequence") != ++sequence)
                throw new InvalidDataException("绘制类型无效，或绘制行缺失、重复。");
            if (type == "draw_indexed") indexedRows++;
            var state = new Signature(type, Integer(row, "elementCount"), Integer(row, "instances"), Flag(row, "blendEnabled"),
                Integer(row, "srcBlend"), Integer(row, "dstBlend"), Integer(row, "blendOp"),
                Integer(row, "srcAlphaBlend"), Integer(row, "dstAlphaBlend"), Integer(row, "alphaBlendOp"),
                Integer(row, "writeMask", 0, 15), Integer(row, "boundPsViews", 0, 128), Flag(row, "psSlotsReflected"));
            Observe(result, new(state), null);
            if (catalog == null && !root.TryGetProperty("drawIdentityVersion", out _) && row.TryGetProperty("identity", out _))
                invalidIdentity ??= "报告缺少一致的绘制身份标记。";
            if (identified == null) continue;
            try
            {
                string? key = FanSequenceBridge.ReadString(row, "drawKey");
                string? multiKey = FanSequenceBridge.ReadString(row, "multiDrawKey");
                Observe(identified, new(state, catalog!.Read(row, state.BoundPsViews, state.WriteMask)),
                    PresetFrameSampler.IsDrawKey(key) ? key : null, PresetFrameSampler.IsDrawKey(multiKey) ? multiKey : null);
            }
            catch (Exception ex) when (ex is InvalidDataException or InvalidOperationException or KeyNotFoundException)
            {
                invalidIdentity = $"第 {sequence} 条绘制的身份不可用。{(ex is InvalidDataException ? ex.Message : "")}";
                identified = null;
            }
        }
        if (indexedRows != indexed) throw new InvalidDataException("绘制类型计数与报告不符。");
        return result;

        void Observe(Dictionary<DrawGroup, Occurrence> groups, DrawGroup group, string? key, string? multiKey = null)
        {
            if (groups.TryGetValue(group, out var occurrence)) occurrence.Add(sequence);
            else groups.Add(group, new(sequence, key, multiKey));
        }
    }

    private static string[] RankedKeys(IEnumerable<Candidate> family, Func<ChangedShot, string?> selector) =>
        family.SelectMany(c => c.ChangedShots).GroupBy(selector)
            .Where(g => g.Key != null && g.Select(hit => hit.ShotNumber).Distinct().Count() >= 2)
            .OrderByDescending(g => g.Count()).Take(8).Select(g => g.Key!).ToArray();

    private static Region ReadRegion(JsonElement root, JsonElement c)
    {
        if (FanSequenceBridge.ReadString(c, "status") != "captured" ||
            FanSequenceBridge.ReadString(c, "stage") != "swapchain_before_reshade_and_dxgi_present")
            throw new InvalidDataException("缺少呈现前的中心画面样本。");
        string? layout = FanSequenceBridge.ReadString(c, "layout");
        int view = Integer(c, "viewFormat"), resource = Integer(c, "resourceFormat");
        bool srgb = Flag(c, "srgb");
        if (!(layout == "rgba8" && view is 28 or 29 && (resource == view || resource == 27) ||
              layout == "bgra8" && view is 87 or 91 && (resource == view || resource == 90)) ||
            srgb != (view is 29 or 91) || Integer(c, "sampleCount") != 1)
            throw new InvalidDataException("需要单采样 RGBA8 或 BGRA8 中心画面。");
        int targetWidth = Integer(root, "width", 1, 16384), targetHeight = Integer(root, "height", 1, 16384);
        int width = Math.Min(Edge, targetWidth), height = Math.Min(Edge, targetHeight);
        int x = (targetWidth - width) / 2, y = (targetHeight - height) / 2;
        if (Integer(c, "targetWidth") != targetWidth || Integer(c, "targetHeight") != targetHeight ||
            Integer(c, "width") != width || Integer(c, "height") != height || Integer(c, "x") != x ||
            Integer(c, "y") != y || Integer(c, "rowBytes") != 4 * width)
            throw new InvalidDataException("中心画面的位置、行宽或尺寸与游戏画幅不符。");
        return new(targetWidth, targetHeight, x, y, width, height, layout!, resource, view, srgb);
    }

    private static (int Different, int Outside, int AboveFirstTolerance) ComparePixels(
        byte[] pixels, byte[] first, byte[] min, byte[] max, bool baseline)
    {
        int different = 0, outside = 0, aboveFirstTolerance = 0;
        for (int i = 0; i < pixels.Length; i += 4)
        {
            bool differs = false, beyond = false, aboveFirst = false;
            for (int j = i; j < i + 3; j++)
            {
                int value = pixels[j];
                differs |= value != first[j];
                if (baseline)
                {
                    aboveFirst |= Math.Abs(value - first[j]) > ChannelTolerance;
                    min[j] = Math.Min(min[j], pixels[j]);
                    max[j] = Math.Max(max[j], pixels[j]);
                }
                else beyond |= value < min[j] - ChannelTolerance || value > max[j] + ChannelTolerance;
            }
            if (differs) different++;
            if (beyond) outside++;
            if (aboveFirst) aboveFirstTolerance++;
        }
        return (different, outside, aboveFirstTolerance);
    }

    private static void MergeMaximum(Dictionary<DrawGroup, int> maxima, Dictionary<DrawGroup, Occurrence> counts)
    {
        foreach (var (key, occurrences) in counts)
            if (occurrences.Count > maxima.GetValueOrDefault(key)) maxima[key] = occurrences.Count;
    }

    private static bool Flag(JsonElement obj, string key) => obj.GetProperty(key).GetBoolean();

    private static int Integer(JsonElement obj, string key, int min = 0, int max = int.MaxValue)
    {
        int value = FanSequenceBridge.ReadInt(obj, key);
        if (value < min || value > max) throw new InvalidDataException($"样本字段 {key} 缺失或超出范围。");
        return value;
    }
}
