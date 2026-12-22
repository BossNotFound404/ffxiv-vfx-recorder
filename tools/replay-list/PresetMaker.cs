using VfxRecorder;

namespace ReplayList;

// One entry of a preset pack, as the recorder imports it; the page adds the group.
internal sealed record PresetEntry(string Path, string Name, string Note, string? Spawn, double? Size, double? Width, IReadOnlyList<PresetPart>? Parts = null);

// The recorder's own rules decide where an effect is played and how large, so both always agree.
internal static partial class PresetMaker
{
    // The recorder keeps one preset for each path: an effect listed under two kinds is given the same one.
    internal static void Fill(Report report, IGameTables tables, string source)
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var groups = report.Effects.SelectMany(e => e.Scene.Select(l => (l.Group, Stem: Stem(e.Path)))).Distinct().ToLookup(g => g.Group, g => g.Stem);
        foreach (var same in report.Effects.Where(e => !e.Missing).GroupBy(e => e.Path.ToLowerInvariant()))
            if (Make(same.ToList(), tables, source, names, groups, report.Sets) is { } preset)
                foreach (var effect in same) effect.Preset = preset;
        FillSets(report, tables, source, names);
    }

    private static void FillSets(Report report, IGameTables tables, string source, HashSet<string> names)
    {
        var paths = new HashSet<string>(StringComparer.Ordinal);
        foreach (var set in report.Sets)
        {
            if (set.Parts.Count is < 2 or > PresetLibrary.MaxParts || set.Parts.Any(p => !tables.Exists(p.Piece.Path))) continue;
            string stage = set.Names.Count == 0 ? "" : set.Names[0], path = $"{PresetLibrary.SetFolder}{Plain(set.Group)}/{(stage == "" ? "all" : Plain(stage))}", free = path;
            for (int n = 2; !paths.Add(free); n++) free = $"{path}-{n}";
            var parts = set.Parts.Select(p => new PresetPart(p.Piece.Path.ToLowerInvariant(), p.Piece.X, p.Piece.Y, p.Piece.Z, p.Piece.Turn, p.Piece.ScaleX, p.Piece.ScaleY, p.Piece.ScaleZ)).ToArray();
            if (parts.Any(p => !p.Valid)) continue;
            string title = $"{EffectList.Scene} {Cut(set.Group, 40)} · {(stage == "" ? "" : Cut(stage, 40) + " ")}整套", name = title;
            for (int n = 2; !names.Add(name); n++) name = $"{title} {n}";
            var note = new List<string> { source, $"{(stage == "" ? "这个机关不分阶段" : "阶段 " + Cut(string.Join("、", set.Names), 300))}，{parts.Length} 个部件一起播放：{Cut(string.Join("、", parts.Select(p => Stem(p.Path))), 500)}。" };
            if (Caveats(set) is { Count: > 0 } caveats) note.AddRange(caveats);
            set.Preset = new(free + ".avfx", name, string.Join("\n", note), EffectPreset.SpawnName(PresetSpawn.Ground), null, null, parts);
        }
    }

    // Where playing the parts together falls short of the fight.
    internal static List<string> Caveats(SceneSet set)
    {
        string Of(IEnumerable<StagePart> parts) => Cut(string.Join("、", parts.Select(p => Stem(p.Piece.Path)).Distinct()), 200);
        var list = new List<string>();
        if (set.Before.Count > 0) list.Add($"上一阶段留下的 {Cut(string.Join("、", set.Before.Select(Stem)), 200)} 会在这时消失或变化，这里没有包含。");
        if (set.Parts.Where(p => p.Switched).ToList() is { Count: > 0 } switched) list.Add($"游戏还会切换 {Of(switched)} 的样式，录制器只能播放默认样式，可能和实战不同。");
        if (set.Parts.Count > 1 && set.Parts.Where(p => p.Start > 0).ToList() is { Count: > 0 } late)
            list.Add($"实战里稍晚出现：{Cut(string.Join("、", late.Select(p => FormattableString.Invariant($"{Stem(p.Piece.Path)} 晚 {p.Start:0.##} 秒"))), 200)}；整套播放时同时出现。");
        if (set.Parts.Where(p => p.Piece.Tilted).ToList() is { Count: > 0 } tilted) list.Add($"{Of(tilted)} 在场景里是倾斜的，录制器只能水平摆放。");
        return list;
    }

    private static string Plain(string text) => Unusual().Replace(text.ToLowerInvariant(), "_") is var plain && plain.Length > 60 ? plain[..60] : plain;

    [System.Text.RegularExpressions.GeneratedRegex("[^a-z0-9_-]")]
    private static partial System.Text.RegularExpressions.Regex Unusual();

    private static PresetEntry? Make(List<Effect> same, IGameTables tables, string source, HashSet<string> names, ILookup<string, string> groups, SceneSet[] sets)
    {
        string path;
        try { path = PresetLibrary.NormalizePath(same[0].Path); }
        catch (InvalidDataException) { return null; }
        string stem = Stem(path);
        // The skill that used it most stands first.
        var skills = same.SelectMany(e => e.Skills.Select(s => (Skill: s, Count: e.SkillUses[s.Id]))).GroupBy(s => s.Skill.Id)
            .Select(g => (g.First().Skill, Count: g.Sum(s => s.Count))).OrderByDescending(s => s.Count).ThenBy(s => s.Skill.Id).ToList();
        var titles = skills.Select(s => Clean(s.Skill.Name)).Where(n => n.Length > 0 && !n.StartsWith("_rsv_", StringComparison.Ordinal)).Distinct().ToList();

        // One skill's name would mislead for what many of them share.
        string name = titles.Count > 4 ? $"通用{same[0].Kind} {Cut(stem, 80)}" : titles.Count > 0 ? $"{Cut(titles[0], 40)} {same[0].Kind}" : $"{same[0].Kind} {Cut(stem, 80)}";
        var scene = same.SelectMany(e => e.Scene).ToList();
        if (titles.Count == 0 && scene.Count > 0) name = $"{EffectList.Scene} {Cut(scene[0].Group, 40)} · {Cut(stem, 60)}";
        if (!names.Add(name)) names.Add(name = $"{name} {Cut(stem, 60)}");

        var note = new List<string> { source };
        if (titles.Count > 0) note.Add("技能：" + Cut(string.Join("、", titles), 500));
        var casters = same.SelectMany(e => e.Casters).Select(Clean).Distinct().ToList();
        if (casters.Count > 0) note.Add("施放者：" + Cut(string.Join("、", casters), 300));

        foreach (var link in scene.Take(3))
        {
            var stages = sets.Where(s => s.Group == link.Group && s.Names.Count > 0 && s.Parts.Any(p => string.Equals(p.Piece.Path, path, StringComparison.OrdinalIgnoreCase))).SelectMany(s => s.Names).Distinct().ToList();
            if (stages.Count > 0) note.Add($"出现在阶段：{Cut(string.Join("、", stages), 300)}。");
            var others = groups[link.Group].Where(s => s != stem).ToList();
            note.Add(others.Count == 0 ? $"机关 {link.Group}，只有这一个部件。" : $"机关 {link.Group} 的部件，同一机关还有：{Cut(string.Join("、", others), 300)}。");
            note.Add("在机关里的位置：" + Place(link));
        }
        if (scene.Count > 3) note.Add($"还用在另外 {scene.Count - 3} 处机关里。");

        SpawnAdvice advice;
        try { advice = SpawnAdvice.FromEffect(tables.Data(path)); }
        catch (InvalidDataException) { advice = SpawnAdvice.FromPath(path); }

        double? size = null, width = null;
        if (advice.Spawn == PresetSpawn.Ground && tables.Marker(path) is { } marker && same.FirstOrDefault(e => e.Kind == EffectList.Area) is not null)
        {
            var sizes = skills.Where(s => s.Skill.Range > 0).GroupBy(s => (s.Skill.Shape, s.Skill.Range, s.Skill.Width))
                .Select(g => (g.Key, Count: g.Sum(s => s.Count))).OrderByDescending(g => g.Count).ToList();
            if (sizes.Count > 0) (size, width) = SizeOf(sizes[0].Key.Shape, sizes[0].Key.Range, sizes[0].Key.Width, marker);
            if (sizes.Count > 0 && size == null) note.Add("大小要自己确认：这种形状不能从技能直接得出。");
            var others = sizes.Skip(1).Select(s => Describe(s.Key.Shape, s.Key.Range, s.Key.Width)).Where(d => d != "").Distinct().ToList();
            if (others.Count > 0) note.Add("这场里还用过：" + Cut(string.Join("、", others), 300));
        }
        else if (advice.Spawn == PresetSpawn.Ground && scene.Count > 0 && scene[0] is var l && l.ScaleX != 1 && l.ScaleX == l.ScaleY && l.ScaleX == l.ScaleZ)
            size = EffectSize.Valid(l.ScaleX);
        else if (same.Any(e => e.Kind is EffectList.Motion or EffectList.Casting) && advice.Spawn == PresetSpawn.Self)
            note.Add("怪物动作里的特效：挂在自己身上时，位置和大小可能和实战不同。");
        return new(path, name, string.Join("\n", note), EffectPreset.SpawnName(advice.Spawn), size, width);
    }

    private static string Stem(string path) => Path.GetFileNameWithoutExtension(path);

    private static string Place(SceneLink l)
    {
        string where = l is { X: 0, Y: 0, Z: 0 } ? "正中心" : FormattableString.Invariant($"偏离中心 X {l.X:0.##}、高 {l.Y:0.##}、Z {l.Z:0.##} 米");
        return where + (l is { ScaleX: 1, ScaleY: 1, ScaleZ: 1 } ? "，原始大小。" : FormattableString.Invariant($"，放大 {l.ScaleX:0.##} × {l.ScaleY:0.##} × {l.ScaleZ:0.##} 倍。"));
    }

    // What to fill in for the recorder to play this skill's size, given the shape it takes the marker for.
    internal static (double? Size, double? Width) SizeOf(int shape, int range, int width, MarkerInfo marker) => shape switch
    {
        1 or 2 or 3 or 5 or 7 or 10 or 13 when EffectSize.Valid(range) is { } r => marker.HasWidth ? EffectSize.Valid(2 * r) is { } w ? (r, w) : (null, null) : (r, null),
        4 or 12 when marker.HasWidth && EffectSize.Valid(range) is { } r && EffectSize.Valid(width) is { } w => (r, w),
        _ => (null, null),   // a cross is put together by the game, a charge is as long as the way to its target
    };

    private static string Describe(int shape, int range, int width) => shape is 4 or 8 or 11 or 12 ? $"{range} × {width} 米" : range > 0 ? $"{range} 米" : "";
    private static string Clean(string text) => string.Concat(text.Where(c => !char.IsControl(c))).Trim();
    private static string Cut(string text, int most) => text.Length <= most ? text : text[..(most - 1)] + "…";
}
