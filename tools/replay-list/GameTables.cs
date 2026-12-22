using System.Text;
using System.Text.RegularExpressions;
using Lumina;
using Lumina.Data;
using Lumina.Data.Structs.Excel;
using Lumina.Excel;
using Lumina.Excel.Sheets;
using VfxRecorder;

namespace ReplayList;

internal sealed partial class GameTables : IGameTables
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
        return actions[id] = new(id, a.Name.ExtractText(), a.Cast100ms / 10.0, a.CastType, a.EffectRange, a.XAxisModifier,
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
        omenUses ??= actionSheet.Where(a => a.Omen.RowId != 0).ToLookup(a => a.Omen.RowId, a => ((int)a.EffectRange, (int)a.CastType, (int)a.XAxisModifier));
        var rows = omens[path].ToList();
        return rows.Count == 0 ? null : EffectSize.Read(rows.SelectMany(r => omenUses[r.RowId]), rows.Any(r => !r.RestrictYScale));
    }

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
