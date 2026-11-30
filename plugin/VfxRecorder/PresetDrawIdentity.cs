using System.Text.Json;
using RoundTableStudio;

namespace VfxRecorder;

// The native IDs identify D3D11 object lifetimes within one probe session.
// Validate their descriptions before using equality to compare samples.
internal sealed class PresetDrawIdentity
{
    internal const int Version = 1;
    internal const string CaptureMode = "draw_identity_terminal_rt0";
    private const int MaxListedShaderViews = 16;

    internal sealed record ResourceShape(uint Format, uint Width, uint Height, uint Depth, uint ArraySize, uint MipLevels,
        uint SampleCount, uint SampleQuality, uint Dimension);
    internal sealed record ViewShape(ulong ResourceId, int Format, int Dimension, int Flags,
        uint FirstMip, uint MipCount, uint FirstSlice, uint SliceCount);
    internal sealed record Binding(int Slot, ulong ViewId, ViewShape View, ResourceShape Resource);
    internal sealed record DepthStencil(bool Bound, ulong ViewId, bool DefaultState, bool DepthTestEnabled,
        bool StencilTestEnabled, int DepthWriteMask, int StencilWriteMask, bool DepthMayWrite, bool StencilMayWrite);
    private sealed record Key(ulong VsId, ulong PsId, string ShaderViews, string Targets, DepthStencil DepthStencil,
        uint ColorMasks, bool Predicated);
    private sealed record Description(string Kind, ResourceShape? Resource = null, ViewShape? View = null);

    private readonly Key key;
    private readonly Binding[] shaderViews;
    private readonly Binding[] targets;
    private readonly Binding? depthTarget;
    internal bool MayWriteColor { get; }
    internal bool Predicated => key.Predicated;
    internal bool MayWriteDepthOrStencil => key.DepthStencil.DepthMayWrite || key.DepthStencil.StencilMayWrite;
    internal string Pass => (MayWriteColor, MayWriteDepthOrStencil) switch
    {
        (true, true) => "color_and_depth_or_stencil",
        (true, false) => "color",
        (false, true) => "depth_or_stencil",
        _ => "no_color_depth_stencil_write_observed",
    };

    private PresetDrawIdentity(Key key, Binding[] shaderViews, Binding[] targets, Binding? depthTarget)
    {
        this.key = key;
        this.shaderViews = shaderViews;
        this.targets = targets;
        this.depthTarget = depthTarget;
        MayWriteColor = key.PsId != 0 && targets.Any(binding => ColorMask(binding.Slot) != 0);
    }

    private int ColorMask(int slot) => (int)(key.ColorMasks >> (4 * slot) & 15);

    internal object ToReport() => new
    {
        key.VsId, key.PsId, key.Predicated, pass = Pass, MayWriteColor, MayWriteDepthOrStencil,
        pixelShaderViewCount = shaderViews.Length, pixelShaderViews = shaderViews.Take(MaxListedShaderViews),
        renderTargets = targets.Select(binding => new { binding, colorWriteMask = ColorMask(binding.Slot) }),
        depthStencil = new { state = key.DepthStencil, binding = depthTarget },
    };

    internal static bool HasVersion(JsonElement report) =>
        FanSequenceBridge.ReadInt(report, "drawIdentityVersion") == Version &&
        FanSequenceBridge.ReadString(report, "pixelCaptureMode") == CaptureMode;

    internal static bool HasCompleteCoverage(JsonElement report) =>
        FanSequenceBridge.ReadString(report, "drawIdentityStatus") == "complete" &&
        FanSequenceBridge.ReadInt(report, "drawIdentityIncompleteRows") == 0 &&
        FanSequenceBridge.ReadInt(report, "indirectDrawsObserved") == 0 &&
        FanSequenceBridge.ReadInt(report, "deferredSubmissionsObserved") == 0;

    internal static string CoverageFailure(JsonElement report)
    {
        int indirect = FanSequenceBridge.ReadInt(report, "indirectDrawsObserved");
        int deferred = FanSequenceBridge.ReadInt(report, "deferredSubmissionsObserved");
        int incomplete = FanSequenceBridge.ReadInt(report, "drawIdentityIncompleteRows");
        if (indirect > 0) return $"有 {indirect} 条间接绘制未取得身份。";
        if (deferred > 0) return $"有 {deferred} 次延迟命令提交未取得绘制身份。";
        if (incomplete > 0) return $"有 {incomplete} 条绘制的身份不完整。";
        return "绘制身份不完整、格式不同或采集扩展会话已变化。";
    }

    internal static string? ReadSession(JsonElement report)
    {
        string? session = FanSequenceBridge.ReadString(report, "drawIdentitySession");
        return session is { Length: 32 } && session.All(ch => ch is >= '0' and <= '9' or >= 'a' and <= 'f')
            ? session : null;
    }

    internal sealed class Catalog
    {
        private readonly Dictionary<ulong, Description> descriptions = [];
        private readonly Dictionary<Key, PresetDrawIdentity> identities = [];

        internal PresetDrawIdentity Read(JsonElement row, int boundPsViews, int writeMask)
        {
            if (!row.TryGetProperty("identity", out var identity) ||
                FanSequenceBridge.ReadString(identity, "status") != "complete")
                throw new InvalidDataException("绘制行缺少完整身份。");

            ulong vs = Id(identity, "vsId"), ps = Id(identity, "psId");
            Register(vs, new("vertex_shader"));
            Register(ps, new("pixel_shader"));
            var shaderViews = ReadBindings(identity, "psSrvs", "shader_resource_view", 128);
            var targets = ReadBindings(identity, "renderTargets", "render_target_view", 8);
            if (shaderViews.Length != boundPsViews)
                throw new InvalidDataException("像素着色器资源绑定数量不一致。");

            var masks = identity.GetProperty("colorWriteMasks");
            if (masks.GetArrayLength() != 8)
                throw new InvalidDataException("颜色写入掩码数量不一致。");
            uint combinedMasks = 0;
            int slot = 0;
            foreach (var value in masks.EnumerateArray())
            {
                if (!value.TryGetUInt32(out uint mask) || mask > 15 || slot == 0 && mask != writeMask)
                    throw new InvalidDataException("颜色写入掩码无效或与绘制状态矛盾。");
                combinedMasks |= mask << (4 * slot++);
            }

            var dsv = identity.GetProperty("depthStencil");
            bool bound = Flag(dsv, "bound");
            Binding? depthTarget = ReadBinding(dsv, "depth_stencil_view", 0, bound, Number(dsv, "viewFlags", 3));
            var depth = new DepthStencil(bound, depthTarget?.ViewId ?? 0, Flag(dsv, "defaultState"),
                Flag(dsv, "depthTestEnabled"), Flag(dsv, "stencilTestEnabled"), Number(dsv, "depthWriteMask", 1),
                Number(dsv, "stencilWriteMask", 255), Flag(dsv, "depthMayWrite"), Flag(dsv, "stencilMayWrite"));
            int flags = depthTarget?.View.Flags ?? 0;
            if (depth.DepthMayWrite != (bound && depth.DepthTestEnabled && depth.DepthWriteMask != 0 && (flags & 1) == 0) ||
                depth.StencilMayWrite && (depthTarget?.View.Format is not (20 or 45) ||
                    !depth.StencilTestEnabled || depth.StencilWriteMask == 0 || (flags & 2) != 0))
                throw new InvalidDataException("深度或模板写入线索与绑定状态矛盾。");

            var key = new Key(vs, ps, SlotKey(shaderViews), SlotKey(targets), depth, combinedMasks, Flag(identity, "predicated"));
            if (!identities.TryGetValue(key, out var result))
            {
                result = new(key, shaderViews, targets, depthTarget);
                identities.Add(key, result);
            }
            return result;
        }

        private static string SlotKey(Binding[] bindings) =>
            string.Join(",", bindings.Select(value => FormattableString.Invariant($"{value.Slot}:{value.ViewId}")));

        private Binding[] ReadBindings(JsonElement identity, string field, string kind, int maxSlots)
        {
            var values = identity.GetProperty(field);
            var bindings = new Binding[values.GetArrayLength()];
            if (bindings.Length > maxSlots) throw new InvalidDataException("绘制视图超过可用槽位。");
            int i = 0;
            foreach (var value in values.EnumerateArray())
                bindings[i++] = ReadBinding(value, kind, Number(value, "slot", maxSlots - 1), true)!;
            Array.Sort(bindings, (a, b) => a.Slot.CompareTo(b.Slot));
            for (i = 1; i < bindings.Length; i++)
                if (bindings[i - 1].Slot == bindings[i].Slot) throw new InvalidDataException("绘制视图槽位重复。");
            return bindings;
        }

        private Binding? ReadBinding(JsonElement entry, string kind, int slot, bool bound, int flags = 0)
        {
            ulong viewId = Id(entry, "viewId"), resourceId = Id(entry, "resourceId");
            var resource = new ResourceShape(UInt(entry, "resourceFormat"), UInt(entry, "width"), UInt(entry, "height"),
                UInt(entry, "depth"), UInt(entry, "arraySize"), UInt(entry, "mipLevels"), UInt(entry, "sampleCount"),
                UInt(entry, "sampleQuality"), UInt(entry, "resourceDimension"));
            var view = new ViewShape(resourceId, Number(entry, "viewFormat"), Number(entry, "viewDimension"), flags,
                OptionalUInt(entry, "firstMip"), OptionalUInt(entry, "mipCount"),
                OptionalUInt(entry, "firstSlice"), OptionalUInt(entry, "sliceCount"));
            if (!bound)
            {
                if (viewId != 0 || view != new ViewShape(0, 0, 0, 0, 0, 0, 0, 0) ||
                    resource != new ResourceShape(0, 0, 0, 0, 0, 0, 0, 0, 0))
                    throw new InvalidDataException("空深度模板槽包含视图信息。");
                return null;
            }
            if (viewId == 0 || resourceId == 0 || view.Dimension == 0 || resource.Dimension == 0)
                throw new InvalidDataException("已绑定的视图缺少对象身份或资源描述。");
            Register(viewId, new(kind, View: view));
            Register(resourceId, new("resource", Resource: resource));
            return new(slot, viewId, view, resource);
        }

        private void Register(ulong id, Description description)
        {
            if (id == 0) return;
            if (!descriptions.TryAdd(id, description) && descriptions[id] != description)
                throw new InvalidDataException("同一绘制对象编号对应不同类型或描述。");
        }
    }

    private static ulong Id(JsonElement item, string key)
    {
        if (!item.TryGetProperty(key, out var value) || value.ValueKind != JsonValueKind.Number ||
            !value.TryGetUInt64(out ulong id))
            throw new InvalidDataException($"绘制身份字段 {key} 无效。");
        return id;
    }

    private static uint UInt(JsonElement item, string key)
    {
        ulong value = Id(item, key);
        if (value > uint.MaxValue) throw new InvalidDataException($"绘制身份字段 {key} 超出范围。");
        return (uint)value;
    }

    private static uint OptionalUInt(JsonElement item, string key) => item.TryGetProperty(key, out _) ? UInt(item, key) : 0;

    private static int Number(JsonElement item, string key, int max = int.MaxValue)
    {
        int number = FanSequenceBridge.ReadInt(item, key);
        if (number < 0 || number > max) throw new InvalidDataException($"绘制身份字段 {key} 无效。");
        return number;
    }

    private static bool Flag(JsonElement item, string key) => item.GetProperty(key).GetBoolean();
}
