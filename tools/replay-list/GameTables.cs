using System.Numerics;
using System.Text;
using System.Text.RegularExpressions;
using Lumina;
using Lumina.Data;
using Lumina.Data.Files;
using Lumina.Data.Parsing.Layer;
using Lumina.Data.Structs.Excel;
using Lumina.Excel;
using Lumina.Excel.Sheets;
using VfxRecorder;

namespace ReplayList;

internal sealed partial class GameTables : IGameTables, IDisposable
{
    private readonly GameData game;
    private readonly Dictionary<uint, ActionInfo?> actions = [];
    private readonly Dictionary<(uint, uint), NpcInfo?> npcs = [];
    private readonly Dictionary<string, IReadOnlyList<string>?> animations = new(StringComparer.Ordinal);
    private readonly Dictionary<uint, string> headMarkers, tethers;
    private readonly ExcelSheet<Lumina.Excel.Sheets.Action> actionSheet;
    private ILookup<string, Omen>? omens;
    private ILookup<uint, (int, int, int)>? omenUses;

    internal GameTables(string sqpack)
    {
        // The Chinese client has only its own language; the others have no Chinese.
        game = Open(sqpack, Language.ChineseSimplified);
        try { actionSheet = game.GetExcelSheet<Lumina.Excel.Sheets.Action>()!; if (!actionSheet.Any()) throw new InvalidDataException(); }
        catch (Exception) { game = Open(sqpack, Language.English); actionSheet = game.GetExcelSheet<Lumina.Excel.Sheets.Action>()!; }
        headMarkers = Paths("Lockon", "vfx/lockon/eff/");
        tethers = Paths("Channeling", "vfx/channeling/eff/");
    }

    // The files it keeps open.
    public void Dispose() => ((object)game as IDisposable)?.Dispose();

    private static GameData Open(string sqpack, Language language) =>
        new(sqpack, new LuminaOptions { PanicOnSheetChecksumMismatch = false, DefaultExcelLanguage = language });

    private Dictionary<uint, string> Paths(string sheetName, string folder)
    {
        var sheet = game.Excel.GetSheet<RawRow>(Language.None, sheetName);
        int column = Enumerable.Range(0, sheet.Columns.Count).First(i => sheet.Columns[i].Type == ExcelColumnDataType.String);
        return sheet.Select(r => (r.RowId, Name: r.ReadStringColumn(column).ExtractText())).Where(r => r.Name.Length > 0)
            .ToDictionary(r => r.RowId, r => $"{folder}{r.Name}.avfx");
    }

    internal string DutyName(ushort id) => game.GetExcelSheet<ContentFinderCondition>()!.GetRowOrDefault(id)?.Name.ExtractText() is { Length: > 0 } name ? name : $"副本 {id}";

    public ActionInfo? Action(uint id)
    {
        if (actions.TryGetValue(id, out var known)) return known;
        if (actionSheet.GetRowOrDefault(id) is not { } a) return actions[id] = null;
        static string? In(string folder, string? name) => string.IsNullOrEmpty(name) ? null : $"{folder}{name}.avfx";
        var start = a.AnimationStart.ValueNullable;
        return actions[id] = new(id, a.Name.ExtractText(), a.Cast100ms / 10.0, EffectSize.ShapeOf(a.Omen.ValueNullable?.Type ?? 0, a.CastType), a.EffectRange, a.XAxisModifier,
            In("vfx/omen/eff/", a.Omen.ValueNullable?.Path.ExtractText()),
            In("vfx/common/eff/", a.VFX.ValueNullable?.VFX.ValueNullable?.Location.ExtractText()),
            In("vfx/common/eff/", start?.VFX.ValueNullable?.Location.ExtractText()),
            start?.Name.ValueNullable?.Key.ExtractText(), a.AnimationEnd.ValueNullable?.Key.ExtractText(), a.ActionTimelineHit.ValueNullable?.Key.ExtractText());
    }

    public NpcInfo? Npc(uint baseId, uint nameId)
    {
        if (npcs.TryGetValue((baseId, nameId), out var known)) return known;
        if (game.GetExcelSheet<BNpcBase>()!.GetRowOrDefault(baseId) is not { } b || game.GetExcelSheet<BNpcName>()!.GetRowOrDefault(nameId) is not { } n)
            return npcs[(baseId, nameId)] = null;
        string? skeleton = b.ModelChara.ValueNullable is { } m ? m.Type switch { 1 => "c0101", 2 => $"d{m.Model:D4}", 3 => $"m{m.Model:D4}", _ => null } : null;
        return npcs[(baseId, nameId)] = new(n.Singular.ExtractText(), b.ModelChara.RowId, skeleton);
    }

    public string? HeadMarker(uint id) => headMarkers.GetValueOrDefault(id);
    public string? Tether(uint id) => tethers.GetValueOrDefault(id);
    public bool Exists(string path) => game.FileExists(path);
    public byte[] Data(string path) => game.GetFile(path)?.Data ?? throw new InvalidDataException("找不到特效文件。");

    // As the recorder's Plugin.Size.cs reads it.
    public MarkerInfo? Marker(string path)
    {
        omens ??= game.GetExcelSheet<Omen>()!.Where(o => !o.Path.IsEmpty).ToLookup(o => $"vfx/omen/eff/{o.Path.ExtractText()}.avfx".ToLowerInvariant());
        omenUses ??= actionSheet.Where(a => a.Omen.RowId != 0).ToLookup(a => a.Omen.RowId, a => ((int)a.EffectRange, EffectSize.ShapeOf(a.Omen.ValueNullable?.Type ?? 0, a.CastType), (int)a.XAxisModifier));
        var rows = omens[path].ToList();
        return rows.Count == 0 ? null : EffectSize.Read(rows.SelectMany(r => omenUses[r.RowId]), 
            MarkerHeight.Of(rows.Select(r => (new MarkerHeight(r.RestrictYScale, r.ExcelPage.ReadInt8(r.RowOffset + 9)), omenUses[r.RowId].Count()))));
    }

    private readonly Dictionary<ushort, Dictionary<int, (SceneGroup, double, double)>> scenes = [];
    private readonly Dictionary<uint, SceneGroup?> objects = [];

    // Only the duties that are an InstanceContent of their own.
    private InstanceContent? Instance(ushort duty) => game.GetExcelSheet<ContentFinderCondition>()!.GetRowOrDefault(duty) is { ContentLinkType: 1 } c
        ? game.GetExcelSheet<InstanceContent>()!.GetRowOrDefault(c.Content.RowId) : null;

    public uint? SceneDirector(ushort duty) => Parts(duty).Count > 0 && Instance(duty) is { } instance ? 0x80030000u | instance.RowId : null;

    public (SceneGroup Group, double X, double Z)? ScenePart(ushort duty, int part) => Parts(duty).TryGetValue(part, out var found) ? found : null;

    // The duty numbers its parts; each number is an object placed in one of the layout files of its area.
    private Dictionary<int, (SceneGroup, double, double)> Parts(ushort duty)
    {
        if (scenes.TryGetValue(duty, out var known)) return known;
        var parts = scenes[duty] = [];
        if (Instance(duty)?.ContentDirectorManagedSG.ValueNullable is not { } managed) return parts;
        var wanted = managed.Where(m => m.LayoutId != 0).ToLookup(m => (uint)m.LayoutId, m => (int)m.SubrowId);
        string area = game.GetExcelSheet<ContentFinderCondition>()!.GetRow(duty).TerritoryType.Value.Bg.ExtractText();
        if (wanted.Count == 0 || !area.Contains('/')) return parts;
        foreach (var name in new[] { "bg", "planmap", "planevent", "planlive", "planner", "vfx", "sound" })
        {
            LgbFile? file;
            try { file = game.GetFile<LgbFile>($"bg/{area[..area.LastIndexOf('/')]}/{name}.lgb"); }
            catch (Exception e) when (e is not OutOfMemoryException) { continue; }   // a layout the library cannot read
            foreach (var placed in file?.Layers.SelectMany(l => l.InstanceObjects) ?? [])
            {
                if (!wanted.Contains(placed.InstanceId) || placed.Object is not LayerCommon.SharedGroupInstanceObject shared) continue;
                var at = placed.Transform;
                if (Group(shared.AssetPath, Matrix4x4.CreateScale(at.Scale.X, at.Scale.Y, at.Scale.Z)) is { } group)
                    foreach (int part in wanted[placed.InstanceId]) parts[part] = (group, Math.Round(at.Translation.X, 1), Math.Round(at.Translation.Z, 1));
            }
        }
        return parts;
    }

    public SceneGroup? ObjectGroup(uint id)
    {
        if (objects.TryGetValue(id, out var known)) return known;
        if (game.GetExcelSheet<EObj>()!.GetRowOrDefault(id) is not { } o) return objects[id] = null;
        string path = o.SgbPath.ValueNullable?.SgbPath.ExtractText() ?? "";
        return objects[id] = path.Length > 0 && Group(path, Matrix4x4.Identity) is { } group ? group : new("", []);
    }

    private SceneGroup? Group(string path, Matrix4x4 root)
    {
        var pieces = new List<ScenePiece>();
        var stages = new List<SceneStage>();
        if (!Collect(path, root, pieces, stages, 0)) return null;
        // What is always there can come from several files inside this one.
        var always = stages.Where(s => s.Names.Count == 0).SelectMany(s => s.Parts).Distinct().ToArray();
        stages.RemoveAll(s => s.Names.Count == 0);
        if (always.Length > 0) stages.Add(new([], always, []));
        return new(GroupName().Replace(path[(path.LastIndexOf('/') + 1)..], ""), pieces.Distinct().ToArray(), stages);
    }

    private bool Collect(string path, Matrix4x4 parent, List<ScenePiece> pieces, List<SceneStage> stages, int depth)
    {
        SgbFile? file;
        try { file = depth < 8 ? game.GetFile<SgbFile>(path) : null; }
        catch (Exception e) when (e is not OutOfMemoryException) { return false; }
        if (file == null) return false;
        var own = new Dictionary<uint, ScenePiece>();
        foreach (var o in file.LayerGroups.SelectMany(g => g.Layers).SelectMany(l => l.InstanceObjects))
        {
            var t = o.Transform;
            var here = Matrix4x4.CreateScale(t.Scale.X, t.Scale.Y, t.Scale.Z) * Matrix4x4.CreateRotationX(t.Rotation.X) * Matrix4x4.CreateRotationY(t.Rotation.Y) *
                Matrix4x4.CreateRotationZ(t.Rotation.Z) * Matrix4x4.CreateTranslation(t.Translation.X, t.Translation.Y, t.Translation.Z) * parent;
            if (o.Object is LayerCommon.SharedGroupInstanceObject inner) Collect(inner.AssetPath, here, pieces, stages, depth + 1);
            else if (o.Object is LayerCommon.VFXInstanceObject { AssetPath.Length: > 0 } effect)
            {
                static double Length(float x, float y, float z) => Math.Round(new Vector3(x, y, z).Length(), 2);
                double high = Length(here.M21, here.M22, here.M23), turn = Math.Round(Math.Atan2(here.M31, here.M33) * 180 / Math.PI, 1);
                pieces.Add(own[o.InstanceId] = new(effect.AssetPath, Math.Round(here.M41, 2), Math.Round(here.M42, 2), Math.Round(here.M43, 2),
                    Length(here.M11, here.M12, here.M13), high, Length(here.M31, here.M32, here.M33), turn == 0 ? 0 : turn, here.M22 < high * 0.999));
            }
        }
        stages.AddRange(SceneStages.Of(SceneStages.Read(file.Data), own));
        return true;
    }

    [GeneratedRegex(@"^sg[a-z]{2}_[a-z0-9]{4}_|\.sgb$")]
    private static partial Regex GroupName();

    public IReadOnlyList<string>? AnimationEffects(string timeline, string? skeleton)
    {
        const string slot = "[SKL_ID]";
        // Helpers without a body are given no skeleton to move.
        if (timeline.Contains(slot)) { if (skeleton == null) return []; timeline = timeline.Replace(slot, skeleton); }
        if (animations.TryGetValue(timeline, out var known)) return known;
        var file = game.GetFile($"chara/action/{timeline}.tmb");
        return animations[timeline] = file == null ? null
            : EffectPath().Matches(Encoding.ASCII.GetString(file.Data)).Select(m => m.Value).Distinct().ToArray();
    }

    [GeneratedRegex(@"[A-Za-z0-9_/]+\.avfx")]
    private static partial Regex EffectPath();
}
