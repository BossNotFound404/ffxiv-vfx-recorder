using System.Collections;
using System.Reflection;
using Dalamud.Plugin;

namespace VfxRecorder;

// Optional adapter for the public preview controls of one verified VFXEditor build.
// Resolve again at playback so unloading or replacing that plugin invalidates the request.
internal sealed class EditorGroundPreview
{
    private static readonly Guid SupportedModule = new("ab6d4acd-dc0a-4803-a94b-ca0d300cd3d3");
    private static readonly Version SupportedVersion = new(1, 9, 4, 6);
    private const string Asset = "vfx/omen/eff/m0119_trap_01t.avfx";
    private const string Unsupported = "联动需要已启用的 VFXEditor 正式版 1.9.4.6。也可以点「开始录制」，再自行播放特效。";
    private readonly Func<bool> active;
    private readonly ICollection queuedLoops;
    private readonly Action<string, bool> onGround;

    private EditorGroundPreview(Type controls)
    {
        const BindingFlags flags = BindingFlags.Public | BindingFlags.Static | BindingFlags.DeclaredOnly;
        var getter = controls.GetProperty("IsActive", flags)?.GetGetMethod();
        var spawn = controls.GetMethod("OnGround", flags, null, [typeof(string), typeof(bool)], null);
        if (getter?.ReturnType != typeof(bool) || spawn?.ReturnType != typeof(void) ||
            controls.GetField("ToLoop", flags)?.GetValue(null) is not ICollection pending)
            throw new InvalidOperationException(Unsupported);
        active = getter.CreateDelegate<Func<bool>>();
        onGround = spawn.CreateDelegate<Action<string, bool>>();
        queuedLoops = pending;
    }

    internal static Assembly FindLoaded(IDalamudPluginInterface pi)
    {
        var candidates = AppDomain.CurrentDomain.GetAssemblies().Where(a => !a.IsDynamic &&
            a.GetName().Name == "VFXEditor").Take(2).ToArray();
        if (candidates.Length != 1) throw new InvalidOperationException(Unsupported);
        var assembly = candidates[0];
        if (assembly.GetName().Version != SupportedVersion ||
            assembly.ManifestModule.ModuleVersionId != SupportedModule ||
            pi.GetPlugin(assembly) is not { InternalName: "VFXEditor", IsLoaded: true, IsDev: false,
                IsThirdParty: false, IsOutdated: false, IsTesting: false } plugin || plugin.Version != SupportedVersion)
            throw new InvalidOperationException(Unsupported);
        return assembly;
    }

    internal static EditorGroundPreview Bind(Assembly assembly)
    {
        var type = assembly.GetType("VfxEditor.Spawn.VfxSpawn");
        if (type == null || !type.IsPublic) throw new InvalidOperationException(Unsupported);
        return new EditorGroundPreview(type);
    }

    internal void RequireEmpty()
    {
        if (active() || queuedLoops.Count != 0)
            throw new InvalidOperationException("VFXEditor 有正在播放或等待循环的预览。请先在编辑器中结束预览，再点联动按钮。");
    }

    internal void Spawn()
    {
        RequireEmpty();
        onGround(Asset, false);
        if (!active())
            throw new InvalidOperationException("VFXEditor 没有确认地面预览。请先在编辑器中查看预览列表，并确认角色已经进入场地。");
    }
}
