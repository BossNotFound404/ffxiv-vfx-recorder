using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using RoundTableStudio;
using static RoundTableStudio.FanSequenceBridge;

namespace VfxRecorder;

internal static class PresetBurst
{
    internal const int Frames = 4;
    internal sealed record Plan(string Identity, SamePresentGroup.Witness[] Keys, PresetPixelWitness.Candidate[] Families,
        int LastShot, int LastPresent);
    internal sealed record Clip(string Index, string Hash, string Token, string[] Reports, string[] ReportHashes,
        int FirstPresent, long[] Ticks, long Frequency, long End);

    internal static bool Supported(JsonElement ready) => ReadFlag(ready,"drawMultiBurstSupported") &&
        ReadInt(ready,"drawMultiBurstFrames") == Frames && ReadFlag(ready,"drawPairPacketSupported") &&
        ReadFlag(ready,"drawMultiKeySupported") && ReadInt(ready,"drawMultiKeyMaxKeys") == 3 && ReadInt(ready,"drawMultiKeyMaxPairs") == 4;

    private static string Hash(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));
    private static void Require(bool ok, string reason) { if (!ok) throw new InvalidDataException(reason); }
    private static long Long(JsonElement node, string key) => node.GetProperty(key).GetInt64();

    internal static async Task<Clip> CaptureAsync(FanProbeSession session, Plan plan, CancellationToken token)
    {
        var ready = ReadReady(session) ?? throw new InvalidOperationException("当前采集扩展尚未准备好，请等就绪后重试。");
        var req = ready.Request;
        Require(Supported(ready.Notice) && req.Shot > plan.LastShot && req.Shot <= int.MaxValue - Frames,
            "四帧扩展或本次游戏镜头不匹配，请使用当前会话重新验证。");
        string[] keys = plan.Keys.Select(w => w.Key).ToArray();
        Require(keys.Length is 2 or 3 && keys.Distinct().Count() == keys.Length && keys.All(PresetFrameSampler.IsDrawKey),
            "本轮缺少已核对的绘制组。");
        string index = Path.Combine(session.Directory, "clip-" + req.Token + ".json");
        string closed = index + ".closed", failed = Path.ChangeExtension(index, ".failed.json");
        Require(!File.Exists(index) && !File.Exists(closed) && !File.Exists(failed), "本次令牌已有四帧采集记录，请重新验证。");
        string command = req.Token + ":draw-keys-burst-packet:" + string.Join(',', keys);
        token.ThrowIfCancellationRequested();
        WriteArmFile(req, command, false);
        var timer = Stopwatch.StartNew();
        while (!File.Exists(closed) && !File.Exists(failed))
        {
            token.ThrowIfCancellationRequested();
            if (timer.Elapsed >= TimeSpan.FromSeconds(20))
                throw new TimeoutException("四帧采集没有在 20 秒内完成封存，未导出序列。");
            await Task.Delay(PollDelay, token).ConfigureAwait(false);
        }
        token.ThrowIfCancellationRequested();
        Require(Encoding.ASCII.GetString(ReadFile(req.ArmPath,128)) == command, "四帧采集请求与本次令牌不符。");
        if (File.Exists(failed))
        {
            using var doc = JsonDocument.Parse(ReadFile(failed, 64 * 1024));
            var f = doc.RootElement;
            Require(!File.Exists(closed) && ReadString(f,"schema") == "same-present-clip-failure-v1" &&
                ReadString(f,"status") == "incomplete" && ReadString(f,"clipId") == req.Token &&
                ReadInt(f,"processId") == session.ProcessId, "四帧失败回执的令牌、进程或状态不符。");
            throw new InvalidDataException($"原生四帧采集未完成（{ReadString(f,"reason")}）。");
        }
        byte[] bytes = ReadFile(index, 1024 * 1024);
        string anchor = Hash(bytes);
        using var indexDoc = JsonDocument.Parse(bytes);
        using var closeDoc = JsonDocument.Parse(ReadFile(closed, 64 * 1024));
        var body = indexDoc.RootElement;
        var seal = closeDoc.RootElement;
        int first = ReadInt(body,"firstPresent");
        long freq = Long(body,"qpcFrequency"), end = Long(body,"endQpc"), lastTick = -1;
        var rows = body.GetProperty("frames");
        Require(ReadString(body,"schema") == "same-present-clip-capture-v1" && ReadString(body,"status") == "complete" &&
            ReadString(body,"timingMode") == "present_qpc" && ReadString(body,"clipId") == req.Token &&
            ReadInt(body,"processId") == session.ProcessId && first > plan.LastPresent && rows.GetArrayLength() == Frames &&
            (long)ReadInt(body,"endPresentExclusive") == (long)first + Frames && freq > 0 &&
            ReadString(seal,"schema") == "same-present-clip-close-v1" && ReadString(seal,"clipId") == req.Token &&
            ReadInt(seal,"processId") == session.ProcessId && ReadString(seal,"indexSha256") == anchor &&
            Long(seal,"endPresentExclusive") == (long)first + Frames && Long(seal,"qpcFrequency") == freq &&
            Long(seal,"endQpc") == end, "四帧索引与封存回执、会话或结束时点不符。");
        var paths = new string[Frames];
        var hashes = new string[Frames];
        var ticks = new long[Frames];
        for (int i = 0; i < Frames; i++)
        {
            token.ThrowIfCancellationRequested();
            int shot = req.Shot + i;
            string name = session.Stem + (shot == 1 ? "" : FormattableString.Invariant($"-shot-{shot}")) + ".json";
            var row = rows[i];
            long tick = Long(row,"qpc");
            Require(ReadInt(row,"index") == i && ReadInt(row,"present") == first+i && tick > lastTick && tick < end &&
                ReadString(row,"report") == name, "采集帧顺序、时点或原始文件名不符。");
            lastTick = tick;
            ticks[i] = tick;
            paths[i] = Path.Combine(session.Directory, name);
            var data = ReadFile(paths[i], 32 * 1024 * 1024);
            hashes[i] = Hash(data);
            using var raw = JsonDocument.Parse(data);
            var frame = raw.RootElement;
            var timing = frame.GetProperty("sequenceTiming");
            Require(hashes[i] == ReadString(row,"sha256") && MatchesSession(frame, session, shot) &&
                ReadInt(frame,"present") == first + i && ReadString(timing,"clipId") == req.Token && ReadFlag(timing,"active") &&
                ReadInt(timing,"index") == i && ReadInt(timing,"count") == Frames && Long(timing,"qpc") == tick &&
                Long(timing,"qpcFrequency") == freq, "采集帧与本次进程、令牌、时点或内容摘要不符。");
            var match = SamePresentGroup.Check(paths[i], hashes[i], frame, plan.Identity, plan.Keys, plan.Families);
            Require(match.Status == "contiguous_evidence" && match.PacketRequested,
                $"第 {i+1} 帧未取得已核对的相邻绘制和冻结数据（{match.Reason}）。");
        }
        return new(index, anchor, req.Token, paths, hashes, first, ticks, freq, end);
    }

    internal static async Task<string> ExportAsync(FrozenDrawControls tool, Clip clip, Plan plan, string parent, CancellationToken token)
    {
        string folder = Path.Combine(parent, "group-sequence-" + Guid.NewGuid().ToString("N"));
        var cmd = new ProcessStartInfo(tool.Tool) { WorkingDirectory = Path.GetDirectoryName(tool.Tool)!,
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true, RedirectStandardOutput = true,
            StandardErrorEncoding = Encoding.UTF8, StandardOutputEncoding = Encoding.UTF8 };
        foreach (string arg in new[] {"group-sequence", clip.Index, "-o", folder}) cmd.ArgumentList.Add(arg);
        var run = await FanSequenceExporter.RunToolForResultAsync(cmd, "四帧序列导出", token).ConfigureAwait(false);
        if (run.ExitCode != 0) throw new InvalidDataException("四帧序列未导出。" + run.Error.Trim());
        token.ThrowIfCancellationRequested();
        using var output = JsonDocument.Parse(run.Output);
        byte[] manifestBytes = ReadFile(Path.Combine(folder,"sequence.json"), 2 * 1024 * 1024);
        using var manifest = JsonDocument.Parse(manifestBytes);
        using var marker = JsonDocument.Parse(ReadFile(Path.Combine(Path.GetDirectoryName(tool.Tool)!,"draw-review-capabilities.json"),4096));
        var printed = output.RootElement;
        var m = manifest.RootElement;
        Require(ReadString(printed,"status") == "sequence_layers" && ReadInt(printed,"count") == Frames &&
            ReadString(printed,"sequenceSha256") == Hash(manifestBytes) &&
            ReadString(printed,"sourceClipSha256") == clip.Hash && ReadString(m,"schema") == "same-present-group-sequence-v1" &&
            ReadInt(m,"count") == Frames && ReadString(m,"clipId") == clip.Token && ReadString(m,"sourceClipSha256") == clip.Hash &&
            ReadString(m,"drawIdentitySession") == plan.Identity && ReadString(m,"evidenceScope") == "active_sampled_window" &&
            ReadString(m,"wholeChangedGameScene") == "unmeasured" &&
            m.GetProperty("requestedKeys").EnumerateArray().Select(k=>k.GetString()).SequenceEqual(plan.Keys.Select(k=>k.Key)) &&
            FrozenDrawControls.IsDigest(ReadString(m,"contentSha256")) && ReadString(printed,"contentSha256") == ReadString(m,"contentSha256") &&
            Hash(ReadFile(Path.Combine(folder,"import_group_sequence.jsx"),256*1024)) == ReadString(m,"importerSha256") &&
            ReadString(m,"importerSha256") == ReadString(marker.RootElement,"groupSequenceImporterSha256"),
            "四帧导出回执、导入脚本或已核对绘制标识不符。");
        var frames = m.GetProperty("frames");
        var paths = m.GetProperty("paths");
        var timeline = m.GetProperty("timeline");
        var offsets = timeline.GetProperty("offsetsSeconds");
        Require(frames.GetArrayLength() == Frames && offsets.GetArrayLength() == Frames && Long(timeline,"qpcFrequency") == clip.Frequency &&
            ReadString(timeline,"originQpc") == FormattableString.Invariant($"{clip.Ticks[0]}") &&
            ReadString(timeline,"endQpcExclusive") == FormattableString.Invariant($"{clip.End}") &&
            timeline.GetProperty("durationSeconds").GetDouble() == (clip.End-clip.Ticks[0])/(double)clip.Frequency &&
            ReadInt(timeline,"displayFps") == 60 && ReadString(timeline,"interpolation") == "hold", "四帧时间映射不符。");
        for (int i = 0; i < Frames; i++)
        {
            token.ThrowIfCancellationRequested();
            var f = frames[i];
            Require(ReadInt(f,"present") == clip.FirstPresent+i && ReadString(f,"qpc") == FormattableString.Invariant($"{clip.Ticks[i]}") &&
                offsets[i].GetDouble() == (clip.Ticks[i]-clip.Ticks[0])/(double)clip.Frequency &&
                ReadString(f,"sourceReport") == Path.GetFileName(clip.Reports[i]) &&
                ReadString(f,"sourceSha256") == clip.ReportHashes[i], "四帧导出目录引用了不同的源帧。");
            foreach (string role in new[] {"multiply", "add"})
            {
                string filename = FormattableString.Invariant($"{i+1:000000}.exr");
                Require(ReadString(paths,role) == role + "/000001.exr" &&
                    Hash(ReadFile(Path.Combine(folder,role,filename), 16*1024*1024)) == ReadString(f.GetProperty("layers"),role),
                    "四帧 EXR 文件与已核对结果不符。");
            }
        }
        token.ThrowIfCancellationRequested();
        return folder;
    }
}
