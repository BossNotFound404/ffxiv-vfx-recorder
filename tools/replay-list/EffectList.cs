using System.Text.Json.Serialization;
using VfxRecorder;

namespace ReplayList;

internal sealed record ActionInfo(uint Id, string Name, double CastSeconds, int Shape, int Range, int Width,
    string? Omen, string? CastEffect, string? StartEffect, string? StartTimeline, string? EndTimeline, string? HitTimeline);
internal sealed record NpcInfo(string Name, uint ModelRow, string? Skeleton);

// One effect of a scene group, with its place, turn (degrees) and scale from the middle of the group.
internal sealed record ScenePiece(string Path, double X, double Y, double Z, double ScaleX, double ScaleY, double ScaleZ, double Turn = 0, bool Tilted = false);
// `Start`: seconds into the stage. `Switched`: the game also changes its look, which nothing here can do.
internal sealed record StagePart(ScenePiece Piece, double Start, bool Switched);
// What is on screen together. No names: the group has no stages, all of it is always there.
internal sealed record SceneStage(IReadOnlyList<string> Names, IReadOnlyList<StagePart> Parts, IReadOnlyList<string> Before);
// What the game puts into a scene as one thing, such as a tower or a pool on the floor.
internal sealed record SceneGroup(string Name, IReadOnlyList<ScenePiece> Pieces, IReadOnlyList<SceneStage>? Stages = null);

internal interface IGameTables
{
    ActionInfo? Action(uint id);
    NpcInfo? Npc(uint baseId, uint nameId);
    string? HeadMarker(uint id);
    string? Tether(uint id);
    // The effects an animation starts; null when there is no such animation file.
    IReadOnlyList<string>? AnimationEffects(string timeline, string? skeleton);
    bool Exists(string path);
    byte[] Data(string path);
    // What the game's actions make of an area marker; null for any other effect.
    MarkerInfo? Marker(string path);
    // What a duty's scene records begin with; null for duties without them.
    uint? SceneDirector(ushort duty);
    (SceneGroup Group, double X, double Z)? ScenePart(ushort duty, int part);
    // An object without effects gives an empty group, an unknown one null.
    SceneGroup? ObjectGroup(uint id);
}

internal sealed record Use(int Attempt, double Seconds, double? X, double? Z, double? Angle);
internal sealed record SceneLink(string Group, int Parts, double X, double Y, double Z, double ScaleX, double ScaleY, double ScaleZ);
internal sealed record Skill(uint Id, string Name, double Cast, int Shape, int Range, int Width);

internal sealed class Effect(string path, string kind)
{
    public string Path { get; } = path;
    public string Kind { get; } = kind;
    public List<Skill> Skills { get; } = [];
    // The scene groups it is part of.
    public List<SceneLink> Scene { get; } = [];
    public SortedSet<string> Casters { get; } = new(StringComparer.Ordinal);
    public List<Use> Uses { get; } = [];
    public bool Missing { get; set; }
    public bool InPresets { get; set; }
    public PresetEntry? Preset { get; set; }
    [JsonIgnore] public Dictionary<uint, int> SkillUses { get; } = [];
}

internal sealed record Attempt(int Number, double Start, double? Pull, double End);

internal sealed record Report(uint Build, bool Complete, Attempt[] Attempts, Effect[] Effects, string[] Problems)
{
    public SceneSet[] Sets { get; init; } = [];
}

// One stage of a scene group. Its preset plays all parts together; a stage of one part needs none.
internal sealed class SceneSet(string group, SceneStage stage)
{
    public string Group { get; } = group;
    public IReadOnlyList<string> Names { get; } = stage.Names;
    public IReadOnlyList<StagePart> Parts { get; } = stage.Parts;
    public IReadOnlyList<string> Before { get; } = stage.Before;
    public bool InPresets { get; set; }
    public PresetEntry? Preset { get; set; }
}

// What the enemies showed in one recording. Players appear nowhere in it: neither names nor ids.
internal static class EffectList
{
    internal const string Area = "地面范围", Casting = "读条", Motion = "技能动作", Hit = "命中", Marker = "点名", Tether = "连线", Scene = "场地机关";

    private const ushort SceneOn = 1, SceneOff = 4;

    internal static Report Read(ReplayFile replay, IGameTables tables)
    {
        var map = PacketMap.Find(replay, tables);
        var problems = new List<string>();
        if (!replay.Complete) problems.Add("录像文件的结尾不完整，只读到了断开之前的部分。");
        if (map.Cast == null) problems.Add("没有认出读条记录：地面范围、读条和技能动作会缺失。");
        if (map.Spawn == null) problems.Add("没有认出角色出现的记录：分不清敌人和玩家的召唤物，技能类特效没有列出。");
        if (map.Control == null) problems.Add("没有认出点名和连线的记录。");
        if (map.Cast != null && map.Results.Count == 0) problems.Add("没有认出技能生效的记录：不读条的技能会缺失。");

        if (map.Scene == null && tables.SceneDirector(replay.Duty) != null) problems.Add("没有场地机关的记录：这场没有出现，或者没有认出来。");

        var attempts = Attempts(replay, map);
        var effects = new Dictionary<(string, string), Effect>();
        var actors = new Dictionary<uint, (NpcInfo? Npc, bool Pet)>();
        var unknownActions = new HashSet<uint>();
        var unknownAnimations = new HashSet<string>();
        var told = new HashSet<(uint Actor, uint Ms, string Path, string Kind)>();
        int strangers = 0;
        var sets = new List<SceneSet>();
        var staged = new HashSet<SceneGroup>(ReferenceEqualityComparer.Instance);
        var lit = new Dictionary<(int Attempt, int Part), ushort>();

        string Name(string name) => replay.HiddenNames.GetValueOrDefault(name, name);

        Use At(uint ms, double? x = null, double? z = null, double? angle = null)
        {
            var attempt = attempts.LastOrDefault(a => a.Start <= ms / 1000.0) ?? attempts[0];
            return new(attempt.Number, Math.Round(ms / 1000.0 - (attempt.Pull ?? attempt.Start), 2), x, z, angle);
        }

        void Add(string? path, string kind, Segment s, Use use, ActionInfo? action, string? caster)
        {
            if (string.IsNullOrEmpty(path)) return;
            if (!effects.TryGetValue((path, kind), out var effect))
                effects[(path, kind)] = effect = new(path, kind) { Missing = !tables.Exists(path) };
            if (action != null && effect.Skills.All(s => s.Id != action.Id))
                effect.Skills.Add(new(action.Id, Name(action.Name), action.CastSeconds, action.Shape, action.Range, action.Width));
            if (!string.IsNullOrEmpty(caster)) effect.Casters.Add(caster);
            // Two parts of one action can name the same effect. Several players marked at once are several effects.
            if (!told.Add((s.Actor, s.Ms, path, kind))) return;
            effect.Uses.Add(use);
            if (action != null) effect.SkillUses[action.Id] = effect.SkillUses.GetValueOrDefault(action.Id) + 1;
        }

        void AddAnimation(string? timeline, string kind, Segment s, Use use, ActionInfo action, NpcInfo npc)
        {
            if (string.IsNullOrEmpty(timeline)) return;
            if (tables.AnimationEffects(timeline, npc.Skeleton) is { } paths) foreach (var path in paths) Add(path, kind, s, use, action, npc.Name);
            else unknownAnimations.Add($"{npc.Skeleton} {timeline}");
        }

        void AddGroup(SceneGroup group, Segment s, Use use)
        {
            int parts = group.Pieces.Select(p => p.Path).Distinct(StringComparer.Ordinal).Count();
            if (staged.Add(group))
                foreach (var stage in group.Stages ?? [])
                    if (!sets.Any(o => o.Group == group.Name && o.Names.SequenceEqual(stage.Names) && o.Parts.SequenceEqual(stage.Parts))) sets.Add(new(group.Name, stage));
            foreach (var piece in group.Pieces)
            {
                Add(piece.Path, Scene, s, use, null, null);
                var links = effects[(piece.Path, Scene)].Scene;
                var link = new SceneLink(group.Name, parts, piece.X, piece.Y, piece.Z, piece.ScaleX, piece.ScaleY, piece.ScaleZ);
                if (!links.Contains(link)) links.Add(link);
            }
        }

        foreach (var s in replay.Segments)
        {
            if (s.Opcode == map.Scene && s.Length == PacketMap.SceneLength)
            {
                int part = replay.Data[s.Offset + PacketMap.ScenePart];
                ushort state = replay.U16(s.Offset + PacketMap.SceneState);
                if (tables.ScenePart(replay.Duty, part) is not { } place) continue;
                var use = At(s.Ms, place.X, place.Z);
                // Lit, then put out again: one appearance.
                bool ends = state == SceneOff && lit.GetValueOrDefault((use.Attempt, part)) == SceneOn;
                lit[(use.Attempt, part)] = state;
                if (!ends) AddGroup(place.Group, s with { Actor = (uint)part }, use);
                continue;
            }
            if (s.Opcode == map.Object && s.Length == PacketMap.ObjectLength)
            {
                if (tables.ObjectGroup(replay.U32(s.Offset + PacketMap.ObjectBase)) is { } group)
                    AddGroup(group, s, At(s.Ms, Math.Round(replay.F32(s.Offset + PacketMap.ObjectX), 1), Math.Round(replay.F32(s.Offset + PacketMap.ObjectZ), 1),
                        Math.Round(replay.U16(s.Offset + PacketMap.ObjectTurn) * 360.0 / 65535 - 180, 1)));
                continue;
            }
            if (s.Opcode == map.Spawn && s.Length == PacketMap.SpawnLength)
            {
                uint owner = replay.U32(s.Offset + PacketMap.SpawnOwner);
                bool pet = PacketMap.IsPlayer(owner) || actors.TryGetValue(owner, out var o) && o.Pet;
                actors[s.Actor] = (tables.Npc(replay.U32(s.Offset + PacketMap.SpawnBase), replay.U32(s.Offset + PacketMap.SpawnName)), pet);
                continue;
            }
            if (s.Opcode == map.Control && s.Length == PacketMap.ControlLength)
            {
                switch (replay.U16(s.Offset))
                {
                    case PacketMap.HeadMarker: Add(tables.HeadMarker(replay.U32(s.Offset + 4)), Marker, s, At(s.Ms), null, null); break;
                    case PacketMap.Tether: Add(tables.Tether(replay.U32(s.Offset + 8)), Tether, s, At(s.Ms), null, null); break;
                }
                continue;
            }
            bool cast = s.Opcode == map.Cast && s.Length == PacketMap.CastLength;
            if (!cast && !map.Results.Contains(s.Opcode) || !PacketMap.IsNpc(s.Actor)) continue;
            if (!actors.TryGetValue(s.Actor, out var actor) || actor.Npc is not { } npc) { strangers++; continue; }
            if (actor.Pet) continue;
            uint id = cast ? replay.U16(s.Offset) : replay.U32(s.Offset + 8);
            if (tables.Action(id) is not { } action) { unknownActions.Add(id); continue; }
            if (cast)
            {
                double Coordinate(int at) => Math.Round(replay.U16(s.Offset + at) * 2000.0 / 65535 - 1000, 1);
                var use = At(s.Ms, Coordinate(24), Coordinate(28), Math.Round(replay.U16(s.Offset + 16) * 360.0 / 65535 - 180, 1));
                Add(action.Omen, Area, s, use, action, npc.Name);
                Add(action.CastEffect, Casting, s, use, action, npc.Name);
                Add(action.StartEffect, Casting, s, use, action, npc.Name);
                AddAnimation(action.StartTimeline, Casting, s, use, action, npc);
            }
            else
            {
                AddAnimation(action.EndTimeline, Motion, s, At(s.Ms), action, npc);
                AddAnimation(action.HitTimeline, Hit, s, At(s.Ms), action, npc);
            }
        }

        if (unknownActions.Count > 0) problems.Add($"有 {unknownActions.Count} 个技能在现在的游戏里查不到，它们的特效没有列出。");
        if (unknownAnimations.Count > 0) problems.Add($"有 {unknownAnimations.Count} 个动作找不到动作文件，动作里的特效没有列出。");
        if (strangers > 0) problems.Add($"有 {strangers} 次技能不知道是谁放的，没有列出。");
        int missing = effects.Values.Count(e => e.Missing);
        if (missing > 0) problems.Add($"有 {missing} 个特效文件在现在的游戏里已经没有了，列表里标为“文件已不在”。");
        var order = new[] { Area, Marker, Tether, Scene, Casting, Motion, Hit };
        return new(replay.Build, replay.Complete, attempts,
            effects.Values.OrderBy(e => Array.IndexOf(order, e.Kind)).ThenBy(e => e.Scene.Count == 0 ? "" : e.Scene[0].Group, StringComparer.Ordinal).ThenByDescending(e => e.Uses.Count).ThenBy(e => e.Path, StringComparer.Ordinal).ToArray(), problems.ToArray()) { Sets = sets.OrderBy(s => s.Group, StringComparer.Ordinal).ToArray() };
    }

    // From one restart to the next. Zero is the first blow a player lands on an enemy: a chapter only marks
    // where the countdown began.
    private static Attempt[] Attempts(ReplayFile replay, PacketMap map)
    {
        double end = replay.Segments.Count == 0 ? 0 : replay.Segments.Max(s => s.Ms) / 1000.0;
        var starts = replay.Chapters.Where(c => c.Type is ReplayFile.Begin or ReplayFile.Restart).Select(c => c.Ms / 1000.0).Where(t => t < end).Order().ToList();
        if (starts.Count == 0) starts.Add(0);
        var blows = replay.Segments.Where(s => map.Results.Contains(s.Opcode) && PacketMap.IsPlayer(s.Actor) && PacketMap.IsNpc(replay.U32(s.Offset))).Select(s => s.Ms / 1000.0).ToList();
        return starts.Select((start, i) =>
        {
            double until = i + 1 < starts.Count ? starts[i + 1] : end;
            double? pull = blows.Where(b => b >= start && b < until).Select(b => (double?)b).FirstOrDefault();
            return new Attempt(i + 1, start, pull, until);
        }).ToArray();
    }
}
