using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using RoundTableStudio;
using static RoundTableStudio.FanSequenceBridge;

namespace VfxRecorder;

internal static class FrozenInputsDiagnostic
{
    private const int PacketBudget = 48 * 1024 * 1024;
    internal sealed record Result(string Status, string? Detail = null, string? Path = null, string? ReportSha256 = null,
        int Shot = 0, int Present = 0, int Family = 0, string? Key = null, int Ordinal = 0, int ChangedRgb = 0,
        string? NativeStatus = null, string? InventoryStatus = null, int TextureBindings = -1, bool DepthInspected = false,
        string? AfterSha256 = null, int PlaneBytes = 0, string Original = "not_tested", string? ReviewFolder = null, string? ReceiptSha256 = null,
        bool Stencil = false, string? PostDepthStencilSha256 = null, int PostBytes = 0, int ChangedStencil = 0, int ByteChangedRgb = 0)
    {
        public string Summary => Status switch
        {
            "unavailable" or "no_witness" => "",
            "captured_frozen_stencil_inputs" => $"第 {Family} 组第 {Ordinal} 笔已冻结模板输入。" +
                (Original == "color_and_stencil_exact" ? $"两次复现均与原始 RGBA 及完整深度模板逐字节相同，模板改变 {ChangedStencil} 个位置。"
                    : "原始颜色与模板尚未通过复核。") + "这笔样本仅用于原场景诊断。",
            "captured_frozen_inputs" => $"第 {Family} 组第 {Ordinal} 笔已冻结当帧输入。" +
                (Original == "baseline_exact" ? "原底复现与该笔采样区 RGBA 逐字节相同。" : "原底复现尚未通过核对。") +
                "换场景后的外观仍待实测。",
            "inventory_only" => $"第 {Family} 组第 {Ordinal} 笔取得{(InventoryStatus == "complete" ? "完整" : "部分")}输入清单，已列出 {TextureBindings} 个纹理绑定。" +
                $"{(Stencil ? "模板诊断" : "冻结当帧输入")}未完成（{Issue(NativeStatus)}），原底未复现。",
            _ => $"{(Stencil ? "模板诊断" : "冻结当帧输入")}未完成（{Short(Detail)}）。",
        };
        private static string Short(string? text) => text is null ? "未取到数据" : text.Length <= 100 ? text : text[..99] + "…";
        private static string Issue(string? status) => status switch
        {
            "unsupported_output_bindings_or_writes" => "输出绑定或深度、模板写入不支持",
            "conditional_texture_and_depth_budget" => "纹理与深度数据超过 48 MiB",
            "stencil_all_inputs_budget" or "conditional_post_stencil_budget" => "模板及输入数据超过 48 MiB",
            _ => Short(status)
        };
    }

    internal static bool Supported(JsonElement ready, bool stencil = false) => ReadFlag(ready,"conditionalDrawPacketSupported") &&
        ReadInt(ready,"conditionalDrawPacketMaxBytes") == PacketBudget && (!stencil || ReadFlag(ready,"conditionalStencilDiagnosticSupported"));

    internal static bool IsStencilWitness(JsonElement row)
    {
        if (row.ValueKind != JsonValueKind.Object || !row.TryGetProperty("pixelCapture",out var cap) || cap.ValueKind != JsonValueKind.Object ||
            !cap.TryGetProperty("pipelineConstraints",out var pipe) || pipe.ValueKind != JsonValueKind.Object ||
            !pipe.TryGetProperty("depthStencil",out var depth) || depth.ValueKind != JsonValueKind.Object || !ReadFlag(depth,"bound") || !ReadFlag(depth,"stencilTestEnabled") ||
            !ReadFlag(depth,"stencilMayWrite") || !IsFalse(depth,"depthMayWrite") || ReadInt(depth,"viewFormat") != 45 ||
            ReadString(pipe,"context") != "immediate" || !IsFalse(pipe,"predicationBound") || ReadInt(pipe,"colorTargetCount") != 1 ||
            ReadInt(pipe,"inspectedOutputUavSlots") != 64 || !pipe.TryGetProperty("colorTargetSlots",out var slots) ||
            slots.ValueKind != JsonValueKind.Array || slots.GetArrayLength() != 1 || slots[0].ValueKind != JsonValueKind.Number ||
            !slots[0].TryGetInt32(out int slot) || slot != 0 ||
            ReadInt(cap,"rtIndex") != 0 || ReadInt(cap,"viewFormat") != 10 || !IsFalse(cap,"srgb")) return false;
        return EmptySlots(pipe,"outputUavSlots") && EmptySlots(pipe,"streamOutputSlots");
    }

    private static bool EmptySlots(JsonElement obj, string name) => obj.TryGetProperty(name,out var list) &&
        list.ValueKind == JsonValueKind.Array && list.GetArrayLength() == 0;
    private static bool IsFalse(JsonElement obj, string name) => obj.TryGetProperty(name,out var value) && value.ValueKind == JsonValueKind.False;

    internal static SamePresentGroup.Witness? Choose(SamePresentGroup.Witness[] witnessed, PresetPixelWitness.Candidate[] candidates,
        IEnumerable<int> strictCaptured)
    {
        var strict = strictCaptured.ToHashSet();
        return witnessed.Where(w => w.ChangedRgb > 0 && w.Family > 0 && w.Family <= candidates.Length &&
            PresetFrameSampler.IsDrawKey(w.Key) && w.Key != "0000000000000000" && candidates[w.Family - 1].MultiKeys.Contains(w.Key))
            .OrderBy(w => !SamePresentGroup.SupportsGroupOutputs(candidates[w.Family - 1].Identity))
            .ThenByDescending(w => {
                var state = candidates[w.Family - 1].Identity.GetProperty("depthStencil").GetProperty("state");
                return ReadFlag(state,"bound") && ReadFlag(state,"depthTestEnabled");
            }).ThenBy(w => strict.Contains(w.Family)).ThenBy(w => w.Family).FirstOrDefault();
    }

    internal static async Task<Result> CollectAsync(bool supported, FanProbeSession session, string sessionId, SamePresentGroup.Witness? selected,
        PresetPixelWitness.Candidate[] candidates, int previousShot, int previousPresent, Action? onArm, CancellationToken token, bool stencil = false)
    {
        if (!supported) return new("unavailable",Stencil:stencil);
        if (selected == null) return new("no_witness",Stencil:stencil);
        FanSequenceRequest? request = null;
        Result? received = null;
        try
        {
            string? path = await PresetFrameSampler.CaptureConditionalAsync(session, selected.Key, previousShot, previousPresent,
                armed => { request = armed; onArm?.Invoke(); }, token, stencil).ConfigureAwait(false);
            if (path == null) return new("unavailable",Stencil:stencil);
            byte[] bytes = ReadFile(path, 32 * 1024 * 1024);
            using var doc = JsonDocument.Parse(bytes);
            string digest = Convert.ToHexStringLower(SHA256.HashData(bytes));
            received = new("incomplete", Path: path, ReportSha256: digest, Shot: request!.Shot,
                Present: ReadInt(doc.RootElement,"present"), Family: selected.Family, Key: selected.Key, Stencil:stencil);
            return Inspect(path, digest, doc.RootElement, sessionId, selected, candidates, stencil);
        }
        catch (Exception ex) when (IsDataError(ex))
        {
            token.ThrowIfCancellationRequested();
            return received != null ? received with { Detail = ex.Message } :
                new("incomplete", ex.Message, Shot: request?.Shot ?? 0, Family: selected.Family, Key: selected.Key, Stencil:stencil);
        }
    }

    internal static Result Inspect(string path, string digest, JsonElement frame, string sessionId, SamePresentGroup.Witness selected,
        PresetPixelWitness.Candidate[] candidates, bool stencil = false)
    {
        var pair = frame.GetProperty("drawPair");
        int ordinal = ReadInt(pair,"directDrawOrdinalCaptured");
        if (!ReadFlag(pair,"conditionalPacketRequested") || ReadFlag(pair,"packetRequested") || ReadFlag(pair,"stencilDiagnosticRequested") != stencil ||
            ReadString(pair,"requestedKey") != selected.Key || PresetDrawIdentity.ReadSession(frame) != sessionId)
            throw new InvalidDataException("冻结输入报告与本轮请求不符。");
        var result = new Result("incomplete", ReadString(pair,"status"), path, digest, ReadInt(frame,"sessionShot"),
            ReadInt(frame,"present"), selected.Family, selected.Key, Math.Max(0,ordinal), Stencil:stencil);
        var expected = candidates[selected.Family - 1];
        if (PresetPixelWitness.FindMatch(frame,[expected],sessionId,ordinal,selected.Key,true) != expected)
            return result with { Detail = ReadString(pair,"status") == "captured" ? "当前绘制身份、范围或 RGB 未匹配" : ReadString(pair,"status") };
        var row = frame.GetProperty("events")[ordinal - 1];
        if (ReadInt(row,"elementCount") != selected.ElementCount || !SamePresentGroup.HasWitnessCoverage(frame,row) || stencil && !IsStencilWitness(row))
            return result with { Detail = "当前绘制范围或目标与已实测样本不符" };
        var cap = row.GetProperty("pixelCapture");
        int changed = PresetPixelWitness.CountNativeRgbChanges(path,frame,ordinal);
        if (changed < 1 || cap.TryGetProperty("drawPacket",out _) || !cap.TryGetProperty("conditionalPacket",out var data) ||
            ReadString(data,"schema") != "frozen-draw-inputs-diagnostic-v1" || ReadString(data,"sceneIndependence") != "unverified" ||
            ReadInt(data,"packetBudgetBytes") != PacketBudget || ReadFlag(data,"stencilDiagnostic") != stencil || stencil && !IsFalse(data,"mergeable"))
            return result with { Detail = "当前中心采样区无已核对的 RGB 变化或诊断格式不符" };
        result = result with { ChangedRgb = changed, ByteChangedRgb = ReadInt(cap,"rgbByteChangedPixels"), NativeStatus = ReadString(data,"status") };
        if (data.TryGetProperty("inventory",out var inventory) && inventory.ValueKind == JsonValueKind.Object &&
            inventory.TryGetProperty("textures",out var textures) && textures.ValueKind == JsonValueKind.Array &&
            ReadString(inventory,"status") is { } inventoryStatus)
            result = result with { Status = "inventory_only", InventoryStatus = inventoryStatus, TextureBindings = textures.GetArrayLength(),
                DepthInspected = inventory.TryGetProperty("depthStencil",out var depth) && ReadFlag(depth,"inspected") };
        if (result.NativeStatus != (stencil ? "captured_frozen_stencil_inputs" : "captured_frozen_inputs") || !ReadFlag(data,"inputsFrozen")) return result;
        int size = checked(ReadInt(cap,"width") * ReadInt(cap,"height") * 8);
        string prefix = path + $".draw-{ordinal}.";
        int postBytes = 0;
        var members = new List<(JsonElement owner,string field,string suffix,string sha,int bytes)> {
            (data,"file",stencil ? "stencil.packet" : "conditional.packet","sha256",0),
            (cap,"beforeFile","before.rgba16f","beforeSha256",size), (cap,"afterFile","after.rgba16f","afterSha256",size) };
        if (stencil)
        {
            var preflight = data.GetProperty("stencilPreflight");
            var depth = data.GetProperty("inventory").GetProperty("depthStencil");
            postBytes = ReadInt(preflight,"postBytes");
            if (!ReadFlag(preflight,"complete") || postBytes is < 4 or >= PacketBudget ||
                postBytes != (long)ReadInt(depth,"width") * ReadInt(depth,"height") * 4 ||
                ReadInt(depth,"viewFormat") != 45 || !ReadFlag(depth,"bound") || !ReadFlag(depth,"inspected"))
                throw new InvalidDataException("模板平面大小、格式或采集清单不符。");
            members.Add((data,"postDepthStencilFile","post.d24s8","postDepthStencilSha256",postBytes));
        }
        foreach (var (owner, field, suffix, sha, expectedSize) in members)
        {
            string file = prefix + suffix;
            if (ReadString(owner,field) != System.IO.Path.GetFileName(file) || (File.GetAttributes(file) & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException("冻结样本的文件名或位置不符。");
            using var stream = File.OpenRead(file);
            if (stream.Length <= 0 || (expectedSize == 0 ? stream.Length > PacketBudget - postBytes : stream.Length != expectedSize) ||
                ReadString(data,sha) != Convert.ToHexStringLower(SHA256.HashData(stream)))
                throw new InvalidDataException("冻结样本的文件长度或内容摘要不符。");
        }
        return result with { Status = result.NativeStatus, AfterSha256 = ReadString(data,"afterSha256"), PlaneBytes = size,
            PostBytes = postBytes, PostDepthStencilSha256 = ReadString(data,"postDepthStencilSha256") };
    }

    internal static async Task<Result> ReviewAsync(Result result, FileInfo assembly, string parent, CancellationToken token)
    {
        bool stencil = result.Stencil;
        if (result.Status != (stencil ? "captured_frozen_stencil_inputs" : "captured_frozen_inputs") || result.Path == null) return result;
        var tool = FrozenDrawControls.Find(assembly,stencil ? "conditionalFrozenStencilV1" : "conditionalFrozenOriginalV1");
        if (tool == null) return result with { Original = "tool_unavailable" };
        string folder = System.IO.Path.Combine(parent,$"{(stencil ? "stencil" : "conditional")}-{Guid.NewGuid():N}");
        try
        {
            var cmd = new ProcessStartInfo(tool.Tool) {
                WorkingDirectory = System.IO.Path.GetDirectoryName(tool.Tool)!, UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardOutput = true, RedirectStandardError = true, StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8 };
            foreach (var arg in new[] {stencil ? "stencil-review" : "conditional-review",result.Path,"-o",folder})
                cmd.ArgumentList.Add(arg);
            var run = await FanSequenceExporter.RunToolForResultAsync(cmd,"冻结输入原底复现",token).ConfigureAwait(false);
            if (run.ExitCode != 0) throw new InvalidDataException(string.IsNullOrWhiteSpace(run.Error) ? "原底复现工具未完成。" : run.Error.Trim());
            byte[] bytes = ReadFile(System.IO.Path.Combine(folder,"receipt.json"),256 * 1024);
            string receipt = Convert.ToHexStringLower(SHA256.HashData(bytes));
            using var doc = JsonDocument.Parse(bytes);
            using var printed = JsonDocument.Parse(run.Output);
            var root = doc.RootElement;
            var source = root.GetProperty("source");
            if (ReadString(root,"schema") != (stencil ? "conditional-frozen-stencil-review-v1" : "conditional-frozen-original-review-v1") ||
                ReadString(root,"status") != (stencil ? "conditional_on_frozen_stencil_inputs" : "conditional_on_frozen_inputs") ||
                ReadString(root,"sceneIndependence") != "unverified" ||
                !root.TryGetProperty("sceneChangeTested",out var sceneChange) || sceneChange.ValueKind != JsonValueKind.False ||
                ReadString(source,"reportSha256") != result.ReportSha256 || ReadInt(source,"ordinal") != result.Ordinal ||
                ReadInt(source,"present") != result.Present || ReadString(root,"trustedReplaySha256") != tool.ReplaySha256 ||
                ReadString(root,"replayOriginalSha256") != result.AfterSha256 || ReadInt(root,"nativeAfterComparedBytes") != result.PlaneBytes ||
                ReadString(printed.RootElement,"status") != ReadString(root,"status") || ReadString(printed.RootElement,"sceneIndependence") != "unverified" ||
                ReadString(printed.RootElement,"sourceSha256") != result.ReportSha256 || ReadString(printed.RootElement,"receiptSha256") != receipt)
                throw new InvalidDataException("原底复现收据与本轮样本、采样区或回放器不符。");
            if (stencil)
            {
                int changedStencil = ReadInt(root,"changedStencil");
                if (!IsFalse(root,"mergeable") || ReadInt(root,"resetDraws") != 2 || ReadInt(root,"changedDepth") != 0 ||
                    ReadInt(root,"changedRgb") != result.ByteChangedRgb || result.ByteChangedRgb < result.ChangedRgb ||
                    result.ByteChangedRgb > result.PlaneBytes / 8 || changedStencil < 0 || changedStencil > result.PostBytes / 4 ||
                    ReadInt(root,"nativeDepthStencilComparedBytes") != result.PostBytes ||
                    ReadString(root,"replayPostDepthStencilSha256") != result.PostDepthStencilSha256 ||
                    ReadString(source.GetProperty("sha256"),"postDepthStencil") != result.PostDepthStencilSha256)
                    throw new InvalidDataException("模板复现收据的写入数、两次回放或完整平面摘要不符。");
                result = result with { ChangedStencil = changedStencil };
            }
            return result with { Original = stencil ? "color_and_stencil_exact" : "baseline_exact",
                ReviewFolder = System.IO.Path.GetFileName(folder), ReceiptSha256 = receipt };
        }
        catch (Exception ex) when (IsDataError(ex))
        {
            token.ThrowIfCancellationRequested();
            return result with { Original = "failed", Detail = ex.Message };
        }
    }

    private static bool IsDataError(Exception e) => e is IOException or InvalidDataException or JsonException or InvalidOperationException or
        UnauthorizedAccessException or KeyNotFoundException or TimeoutException or System.ComponentModel.Win32Exception or
        ArgumentOutOfRangeException or OverflowException or FormatException;
}
