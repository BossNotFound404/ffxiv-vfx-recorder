using System.Buffers.Binary;
using System.Text;
using System.Text.Json;
using ReplayList;
using VfxRecorder;

// Made-up recordings: no game and no real recording is needed.
const uint Player = 0x10AABBCC, Boss = 0x40000001, Pet = 0x40000002, PetsPet = 0x40000003;
const string PlayerName = "某位玩家";
int checks = 0;
// A pack saved from the page, imported by the recorder's own code into a copy of a library.
if (args is [var packFile, var libraryFolder])
{
    var copy = new PresetLibrary(libraryFolder);
    var before = copy.Presets.ToDictionary(p => p.Path);
    Console.WriteLine(copy.ImportFile(packFile));
    foreach (var p in copy.Presets.Where(p => !before.ContainsKey(p.Path))) Console.WriteLine($"{p.Group} | {p.Name} | {p.Spawn} | {p.Size} x {p.Width} | {p.Path} | {p.Note.Replace("\n", " / ")}");
    Console.WriteLine(before.Values.All(p => copy.Presets.Contains(p)) ? "原有预设没有变" : "原有预设被改动");
    return;
}
void Check(bool ok, string what) { checks++; if (!ok) throw new Exception("没有通过：" + what); }

foreach (var (cast, spawn, control, result) in new (ushort, ushort, ushort, ushort)[] { (804, 300, 373, 872), (567, 502, 153, 99) })
{
    var made = new Made();
    made.Rsv("_rsv_7_x", "真名");
    made.Chapter(5, 1000); made.Chapter(1, 2000); made.Chapter(2, 60000); made.Chapter(1, 61000);
    made.Add(500, 744, 1000, Player, b => Encoding.UTF8.GetBytes(PlayerName).CopyTo(b[600..]));
    Spawn(1000, Boss, 0xE0000000); Spawn(1000, Pet, Player); Spawn(1000, PetsPet, Pet);
    foreach (uint start in new uint[] { 10000, 70000 })
    {
        Result(start, Player, 9, Boss);
        for (uint i = 0; i < 4; i++) { Cast(start + 5000 + i * 5000, Boss, 7, 5); Result(start + 9900 + i * 5000, Boss, 7, Player); }
        Cast(start + 6000, Pet, 7, 5); Cast(start + 6000, PetsPet, 7, 5);
        Result(start + 30000, Boss, 8, Player);
        Scene(start + 3000, 1, 2); Scene(start + 6000, 4, 2); Scene(start + 9000, 4, 2); Scene(start + 12000, 1, 3);
        made.Add((ushort)(cast + 1), 64, start + 4000, Boss, b => { b[1] = 7; U32(b, 4, 2015000); U16(b, 34, 32767); BinaryPrimitives.WriteSingleLittleEndian(b[52..], 98.84f); BinaryPrimitives.WriteSingleLittleEndian(b[60..], 81); });
        made.Add((ushort)(cast + 2), 16, start + 3000, Player, b => U32(b, 0, 7));
        Control(start + 1000, 20, 0, 0); Control(start + 1100, 21, 0, 0);
        Control(start + 2000, 34, 3, 0); made.Add(control, 24, start + 2000, Player, b => { U16(b, 0, 34); U32(b, 4, 3); }); Control(start + 3000, 35, 0, 4);
    }
    var replay = new ReplayFile(made.Bytes());
    var map = PacketMap.Find(replay, new Fake());
    Check(map.Cast == cast && map.Spawn == spawn && map.Control == control && map.Results.SetEquals([result]), "按内容认出每种记录");
    var report = EffectList.Read(replay, new Fake());
    Check(map.Scene == cast + 3 && map.Object == cast + 1, "按内容认出场地机关和场景物件");
    var pillar = report.Effects.Single(e => e.Path == "bg/a/pillar.avfx");
    Check(pillar.Kind == EffectList.Scene && pillar.Uses.Count == 6 && pillar.Uses[0] is { Attempt: 1, Seconds: 3, X: 100, Z: 92, Angle: null }, "亮起再熄灭只算一次，位置来自场景");
    Check(pillar.Scene.Single() is { Group: "b1", Parts: 2 } && report.Effects.Single(e => e.Path == "bg/a/glow.avfx").Scene.Single() is { Y: 1.5, ScaleX: 2 }, "同一机关的部件连在一起");
    Check(report.Effects.Single(e => e.Path == "bg/a/object.avfx").Uses[0] is { Seconds: 4, X: 98.8, Z: 81, Angle: 0 }, "场景物件带位置");
    Check(report.Complete && report.Problems.Length == 0, "完整的录像没有警告：" + string.Join(" ", report.Problems));
    Check(report.Attempts.Length == 2 && report.Attempts[0].Pull == 10 && report.Attempts[1].Pull == 70, "分出两次开怪");
    var area = report.Effects.Single(e => e.Kind == EffectList.Area);
    Check(area.Path == "omen" && area.Uses.Count == 8, "玩家召唤物的读条不算");
    Check(area.Uses[0] is { Attempt: 1, Seconds: 5, X: 100, Z: 90 } && area.Uses[4] is { Attempt: 2, Seconds: 5 }, "时间从开怪算起，位置正确");
    Check(area.Skills.Single() is { Name: "真名", Range: 40, Width: 10 }, "代号换成真名");
    Check(report.Effects.Single(e => e.Path == "instant").Uses.Count == 2, "不读条的技能也列出");
    Check(report.Effects.Single(e => e.Kind == EffectList.Marker) is { Path: "mark3", Uses.Count: 4 } && report.Effects.Single(e => e.Kind == EffectList.Tether).Path == "tether4", "点名和连线");
    string json = JsonSerializer.Serialize(report);
    string plain = JsonSerializer.Serialize(report, new JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
    Check(plain.Contains("真名") && !plain.Contains(PlayerName) && !json.Contains(Player.ToString()), "清单里没有玩家的名字和编号");

    // The recorder's own list (R7).
    var picked = ReplayPick.Read(made.Bytes(), new Fake(), id => "副本" + id, new DateTime(2026, 12, 20), default);
    Check(picked is { Duty: "副本5", Pulls: 2 } && picked.Rows.Where(r => r.Count > 0).Select(r => (r.Kind, r.Count)).SequenceEqual(report.Effects.Select(e => (e.Kind, e.Uses.Count))), "录制器里的清单和网页一致");
    Check(picked.Rows.First(r => r.Kind == EffectList.Area) is { First: "第 1 次 0:05.0", Entry: null, Info: "不能做成预设" } && ReplayPick.Shape(12, 40, 10) == "直线 40 × 10 米" && picked.Rows.All(r => !r.Detail.Contains(PlayerName) && !r.Detail.Contains(Player.ToString())), "写明首次出现和大小，没有玩家的名字和编号");
    var stopped = new CancellationTokenSource(); stopped.Cancel();
    try { ReplayPick.Read(made.Bytes(), new Fake(), id => "", default, stopped.Token); Check(false, "取消后应停止"); } catch (OperationCanceledException) { }

    var cut = made.Bytes()[..^5];
    Check(!new ReplayFile(cut).Complete && EffectList.Read(new ReplayFile(cut), new Fake()).Problems.Any(p => p.Contains("不完整")), "断开的录像会说明");

    void Scene(uint ms, ushort state, byte part) => made.Add((ushort)(cast + 3), 16, ms, Player, b => { U32(b, 0, 0x80037000); U16(b, 4, state); b[8] = part; });
    void Spawn(uint ms, uint id, uint owner) => made.Add(spawn, 656, ms, id, b => { U32(b, 64, 1000); U32(b, 68, 2000); U32(b, 84, owner); U16(b, 112, 333); });
    void Cast(uint ms, uint id, ushort action, float seconds) => made.Add(cast, 32, ms, id, b =>
    { U16(b, 0, action); BinaryPrimitives.WriteSingleLittleEndian(b[8..], seconds); U16(b, 24, Place(100)); U16(b, 28, Place(90)); });
    void Result(uint ms, uint id, uint action, uint target) => made.Add(result, 632, ms, id, b => { U32(b, 0, target); U32(b, 8, action); });
    void Control(uint ms, ushort what, uint a, uint c) => made.Add(control, 24, ms, Boss, b => { U16(b, 0, what); U32(b, 4, a); U32(b, 8, c); });
}

// Nothing to recognise: say so, and do not guess.
var empty = new Made(); empty.Add(1, 40, 5, Boss, _ => { });
var nothing = EffectList.Read(new ReplayFile(empty.Bytes()), new Fake());
Check(nothing.Effects.Length == 0 && nothing.Problems.Length == 4 && nothing.Attempts.Length == 1, "认不出时说明原因，不猜");
bool refused = false;
try { _ = new ReplayFile(new byte[2000]); } catch (InvalidDataException) { refused = true; }
Check(refused, "不是录像的文件被拒绝");

// Sizes, and a pack the recorder itself accepts.
var round = new MarkerInfo(MarkerShape.Round, [], new(true)); var line = new MarkerInfo(MarkerShape.Line, [], new(true));
Check(PresetMaker.SizeOf(13, 40, 0, round) == (40, null) && PresetMaker.SizeOf(12, 60, 80, line) == (60, 80), "扇形用半径，直线用长和宽");
Check(EffectSize.For(line, 6, PresetMaker.SizeOf(2, 6, 0, line).Width, null).Scale is { X: 6, Z: 6 }, "直线提示被圆形技能使用时仍是圆的");
Check(PresetMaker.SizeOf(11, 40, 6, new(MarkerShape.Cross, [], new(true))) == (40, 6), "十字用技能的长和宽");
Check(PresetMaker.SizeOf(8, 40, 10, line) == (null, null) && PresetMaker.SizeOf(12, 40, 10, round) == (null, null), "得不出的大小留空");
Effect Made2(string path, string kind, params (uint Id, string Name, int Shape, int Range, int Width, int Count)[] skills)
{
    var e = new Effect(path, kind);
    foreach (var s in skills) { e.Skills.Add(new(s.Id, s.Name, 5, s.Shape, s.Range, s.Width)); e.SkillUses[s.Id] = s.Count; }
    return e;
}
var two = new[] {
    Made2("vfx/omen/eff/a.avfx", EffectList.Area, (1, "少", 12, 60, 80, 1), (2, "多", 12, 100, 16, 3)),
    Made2("vfx/x/B.avfx", EffectList.Casting, (3, "同名", 1, 0, 0, 1)), Made2("vfx/x/b.avfx", EffectList.Motion, (3, "同名", 1, 0, 0, 1)),
    Made2("vfx/x/c.avfx", EffectList.Casting, (4, "同名", 1, 0, 0, 1)), Made2("vfx/lockon/eff/d.avfx", EffectList.Marker), Made2("bad path.avfx", EffectList.Motion) };
PresetMaker.Fill(new(1, true, [], two, []), new Fake(), "来源");
Check(two[0].Preset is { Name: "多 地面范围", Spawn: "ground", Size: 100, Width: 16 } first && first.Note.Contains("60 × 80 米"), "取用得最多的大小，其余写进备注");
Check(two[1].Preset == two[2].Preset && two[1].Preset!.Path == "vfx/x/b.avfx" && two[3].Preset!.Name != two[1].Preset!.Name && two[4].Preset!.Name == "点名 d" && two[5].Preset == null, "一个路径一个预设，名字不重复");
var shared = Made2("vfx/x/e.avfx", EffectList.Casting, [.. Enumerable.Range(1, 5).Select(i => ((uint)i, "技能" + i, 1, 0, 0, 1))]);
PresetMaker.Fill(new(1, true, [], [shared], []), new Fake(), "来源");
Check(shared.Preset!.Name == "通用读条 e", "很多技能共用的特效不用某一个技能的名字");
var parts = new[] { Made2("bg/a/pillar.avfx", EffectList.Scene), Made2("bg/a/glow.avfx", EffectList.Scene) };
parts[0].Scene.Add(new("b1", 2, 0, 0, 0, 1, 1, 1)); parts[1].Scene.Add(new("b1", 2, 0, 1.5, 0, 2, 2, 2));
PresetMaker.Fill(new(1, true, [], parts, []), new Fake(), "来源");
Check(parts[0].Preset is { Name: "场地机关 b1 · pillar" } p0 && p0.Note.Contains("还有：glow") && p0.Note.Contains("正中心，原始大小") && parts[1].Preset!.Note.Contains("高 1.5") && parts[1].Preset!.Note.Contains("放大 2 × 2 × 2 倍") && parts[1].Preset!.Size == 2 && parts[0].Preset!.Size == null, "预设写明同一机关的部件、位置和大小");
// Stages: a made-up scene file, as the pool of black water is built.
var file = SceneFile(("on", [(1, "C019", 0, 0), (2, "C058", 0, 0), (4, "C058", 6, 0)]), ("on_a", [(1, "C019", 0, 0), (2, "C058", 0, 0), (4, "C058", 6, 0)]),
    ("off", [(1, "C019", 0, 0), (2, "C019", 0, 0)]), ("down", [(1, "C058", 0, 0), (1, "C059", 0, 3), (2, "C059", 0, 1)]));
var timelines = SceneStages.Read(file);
Check(timelines.Select(t => t.Name).SequenceEqual(["on", "on_a", "off", "down"]) && timelines[3].Commands.SequenceEqual([new(1, StageAction.Show, 0), new(1, StageAction.Switch, 0), new(2, StageAction.Fade, 0)]), "读出阶段和每条命令");
ScenePiece P(string name) => new($"bg/a/{name}.avfx", 0, 0, 0, 1, 1, 1);
var stages = SceneStages.Of(timelines, new Dictionary<uint, ScenePiece> { [1] = P("small"), [2] = P("big"), [4] = P("edge") with { X = 3, Turn = 90 }, [9] = P("always") });
Check(stages is [{ Names: ["on", "on_a"], Before: [] } a1, { Names: ["down"], Before: ["bg/a/big.avfx"] } b1] && a1.Parts.Select(p => Path.GetFileNameWithoutExtension(p.Piece.Path)).SequenceEqual(["big", "edge", "always"]) && a1.Parts[1].Start == 0.2 &&
    b1.Parts is [{ Switched: true }, { Switched: false }], "相同的阶段合并，只会消失的不列，一直在的部件算进每个阶段");
Check(SceneStages.Read([]).Count == 0 && SceneStages.Read(new byte[200]).Count == 0 && SceneStages.Read(file[..^30]).Count == 0, "读不懂的场景文件没有阶段，不报错");
Check(SceneStages.Of([], new Dictionary<uint, ScenePiece> { [1] = P("x"), [2] = P("y") }) is [{ Names: [], Parts.Count: 2 }], "没有阶段的机关所有部件一起显示");
var sets = new Report(1, true, [], [], []) { Sets = [.. stages.Select(s => new SceneSet("b1", s)), new SceneSet("b1", stages[0]), new SceneSet("b2", new(["only"], [new(P("x"), 0, false)], []))] };
PresetMaker.Fill(sets, new Fake(), "来源");
var set = sets.Sets[0].Preset!;
Check(set is { Path: "vfx/scene_set/b1/on.avfx", Name: "场地机关 b1 · on 整套", Spawn: "ground", Parts: [_, { X: 3, Turn: 90 }, _] } && set.Note.Contains("edge 晚 0.2 秒") && sets.Sets[1].Preset!.Note.Contains("切换 small 的样式") && sets.Sets[1].Preset!.Note.Contains("留下的 big"), "整套预设写明部件和与实战的差别");
Check(sets.Sets[2].Preset!.Path != set.Path && sets.Sets[2].Preset!.Name != set.Name && sets.Sets[3].Preset == null, "整套不重名，单个部件不做整套");
string temp = Directory.CreateTempSubdirectory("replay-list-").FullName;
try
{
    var library = new PresetLibrary(temp);
    library.SavePreset("vfx/x/c.avfx", "我的名字", "我的备注", PresetLibrary.DefaultGroup);
    var web = new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
    var entries = two.Where(e => e.Preset != null).Select(e => e.Preset!).Append(set).Distinct().Select(p => { var o = JsonSerializer.SerializeToNode(p, web)!.AsObject(); o["group"] = "副本"; return o; }).ToArray();
    string pack = Path.Combine(temp, "pack.json");
    File.WriteAllText(pack, JsonSerializer.Serialize(new { schema = "vfx-recorder-preset-pack", version = 1, groups = new[] { "副本" }, presets = entries }));
    library.ImportFile(pack);
    Check(library.Presets.Single(p => p.Path == "vfx/omen/eff/a.avfx") is { Group: "副本", KnownSpawn: PresetSpawn.Ground, Size: 100, Width: 16 }, "录制器导入后带着位置和长宽");
    Check(library.Presets.Single(p => p.Path == "vfx/x/c.avfx") is { Name: "我的名字", Note: "我的备注" } && library.Presets.Count == 7, "已有的预设不改动");
    // The recorder adds the same presets without a file.
    string other = Path.Combine(temp, "other");
    var direct = new PresetLibrary(other);
    direct.SavePreset("vfx/x/c.avfx", "我的名字", "我的备注", PresetLibrary.DefaultGroup);
    var chosen = two.Where(e => e.Preset != null).Select(e => e.Preset!).Append(set).Distinct().Select(p => ReplayPick.ToPreset(p, "x")).ToArray();
    var (where, fresh) = direct.AddAll(" 副本 ", chosen);
    string Plain(PresetLibrary l) => JsonSerializer.Serialize(l.Presets.Select(p => new { p.Path, p.Name, p.Note, p.Group, p.Spawn, p.Size, p.Width, p.Height, p.Parts }));
    Check(where == "副本" && fresh.Count == 4 && Plain(direct) == Plain(library) && Plain(new PresetLibrary(other)) == Plain(library), "直接加入和导入文件的结果一样");
    var kept = Directory.GetFiles(other, "*.bak");
    Check(kept.Length == 1 && !File.ReadAllText(kept[0]).Contains("scene_set"), "加入前的预设库留有备份");
    Check(direct.AddAll("副本", chosen).Added.Count == 0 && Directory.GetFiles(other, "*.bak").Length == 1, "全都有了就不写入");
    string saved = File.ReadAllText(Path.Combine(other, "effect-presets.json"));
    foreach (var wrong in new[] { new EffectPreset("bad path", "x", "", ""), new EffectPreset("vfx/x/new.avfx", "", "", ""), new EffectPreset(PresetLibrary.SetFolder + "a/b.avfx", "x", "", "") })
    {
        bool threw = false;
        try { direct.AddAll("新分组", [new("vfx/x/good.avfx", "好的", "", ""), wrong]); } catch (InvalidDataException) { threw = true; }
        Check(threw && File.ReadAllText(Path.Combine(other, "effect-presets.json")) == saved, "有一个不对就整批不加");
    }
    // Finding recordings.
    string games = Path.Combine(temp, "game"), replays = Path.Combine(games, "My Games", "FINAL FANTASY XIV - A Realm Reborn", "replay");
    Check(ReplayPick.Folder(games, temp) == null, "没有录像文件夹时不报错");
    Directory.CreateDirectory(Path.Combine(replays, "deleted"));
    var big = new byte[1_200_000]; "FFXIVREPLAY"u8.CopyTo(big); big[0x20] = 5;
    for (int i = 0; i < 33; i++) { string at = Path.Combine(replays, i % 2 == 0 ? "" : "deleted", i + ".dat"); File.WriteAllBytes(at, big); File.SetLastWriteTime(at, new DateTime(2026, 1, 1).AddDays(i)); }
    File.WriteAllBytes(Path.Combine(replays, "small.dat"), big[..2000]); File.WriteAllBytes(Path.Combine(replays, "strange.dat"), new byte[1_200_000]);
    var recent = ReplayPick.Recent(ReplayPick.Folder(temp, games)!);
    Check(recent.Length == ReplayPick.Listed && Path.GetFileName(recent[0].File) == "32.dat" && recent[0].Duty == 5 && ReplayPick.Load(recent[0].File).Length == big.Length, "列出最近的录像，跳过太短的和不是录像的");
    Check(ReplayPick.Clock(-0.04) == "0:00.0" && ReplayPick.Clock(-61.26) == "-1:01.3" && ReplayPick.Clock(59.97) == "1:00.0", "时间写法");
    Check(library.Presets.Single(p => p.IsSet).Parts is [{ Path: "bg/a/big.avfx" }, { X: 3, Turn: 90 }, _], "录制器导入整套后带着全部部件");
}
finally { Directory.Delete(temp, true); }
Console.WriteLine($"replay-list checks passed: {checks}");

// The part of a scene file that holds its timelines: entry -> name, slots, animation data.
static byte[] SceneFile(params (string Name, (uint Object, string Tag, int Frame, int Trigger)[] Commands)[] timelines)
{
    var body = new List<byte>(new byte[0x14 + 0x24]);
    void Int(int v) => body.AddRange(BitConverter.GetBytes(v)); void Short(int v) => body.AddRange(BitConverter.GetBytes((short)v)); void Text(string t) => body.AddRange(Encoding.ASCII.GetBytes(t));
    void Put(int at, int v) { var b = BitConverter.GetBytes(v); for (int i = 0; i < 4; i++) body[at + i] = b[i]; }
    int table = body.Count; Int(8); Int(timelines.Length);
    int first = body.Count; body.AddRange(new byte[0x2C * timelines.Length]);
    for (int i = 0; i < timelines.Length; i++)
    {
        int entry = first + 0x2C * i; var (name, commands) = timelines[i];
        Put(entry + 4, body.Count - entry); Text(name + "\0");
        var objects = commands.Select(c => c.Object).Distinct().ToList();
        Put(entry + 8, body.Count - entry); Put(entry + 12, objects.Count);
        for (int s = 0; s < objects.Count; s++) { Int(100 + s); Int((int)objects[s]); }
        Put(entry + 20, body.Count - entry);
        Text("TMLB"); Int(0); Int(objects.Count * 2 + commands.Length);
        var lists = new List<(int At, int From, int[] Ids)>();
        for (int s = 0; s < objects.Count; s++)
        {
            int at = body.Count; Text("TMAC"); Int(28); Short(1000 + s); Short(100 + s); Int(0); Int(0); Int(0); Int(1); lists.Add((at + 20, at + 8, [2000 + s]));
            at = body.Count; Text("TMTR"); Int(24); Short(2000 + s); Short(0); Int(0); Int(0); Int(0);
            var own = Enumerable.Range(0, commands.Length).Where(c => commands[c].Object == objects[s]).Select(c => 3000 + c).ToArray(); Put(at + 16, own.Length); lists.Add((at + 12, at + 8, own));
        }
        for (int c = 0; c < commands.Length; c++) { Text(commands[c].Tag); Int(28); Short(3000 + c); Short(commands[c].Frame); Int(1); Int(77); Int(commands[c].Trigger); Int(0); }
        foreach (var (at, from, ids) in lists) { Put(at, body.Count - from); foreach (int id in ids) Short(id); }
    }
    Put(0x24, table - 0x14);
    return [.. body];
}
static void U16(Span<byte> b, int at, ushort v) => BinaryPrimitives.WriteUInt16LittleEndian(b[at..], v);
static void U32(Span<byte> b, int at, uint v) => BinaryPrimitives.WriteUInt32LittleEndian(b[at..], v);
static ushort Place(double metres) => (ushort)Math.Round((metres + 1000) * 65535 / 2000);

sealed class Fake : IGameTables
{
    public ActionInfo? Action(uint id) => id switch
    {
        7 => new(7, "_rsv_7_x", 5, 12, 40, 10, "omen", "cast", null, null, "move", null),
        8 => new(8, "瞬发", 0, 1, 0, 0, null, null, null, null, "move8", null),
        9 => new(9, "玩家技能", 0, 1, 0, 0, null, null, null, null, "player", null),
        _ => null,
    };
    public NpcInfo? Npc(uint baseId, uint nameId) => (baseId, nameId) == (1000, 2000) ? new("首领", 333, "m0001") : null;
    public string? HeadMarker(uint id) => id == 3 ? "mark3" : null;
    public string? Tether(uint id) => id == 4 ? "tether4" : null;
    public IReadOnlyList<string>? AnimationEffects(string timeline, string? skeleton) => timeline == "move8" ? ["instant"] : timeline == "move" ? ["motion"] : null;
    public bool Exists(string path) => true;
    // Scene effects hang on nobody; the others cannot be read here.
    public byte[] Data(string path) => path.StartsWith("bg/") ? [0x58, 0x46, 0x56, 0x41, 0, 0, 0, 0] : throw new InvalidDataException();
    public uint? SceneDirector(ushort duty) => duty == 5 ? 0x80037000 : null;
    public (SceneGroup Group, double X, double Z)? ScenePart(ushort duty, int part) => part is 2 or 3
        ? (new("b1", [new("bg/a/pillar.avfx", 0, 0, 0, 1, 1, 1), new("bg/a/glow.avfx", 0, 1.5, 0, 2, 2, 2)]), 100, 92) : null;
    public SceneGroup? ObjectGroup(uint id) => id == 2015000 ? new("b2", [new("bg/a/object.avfx", 0, 0, 0, 1, 1, 1)]) : null;
    public MarkerInfo? Marker(string path) => path.StartsWith("vfx/omen/") ? new(MarkerShape.Line, [], new(true)) : null;
}

sealed class Made
{
    internal delegate void Fill(Span<byte> body);
    private readonly List<(uint Type, uint Ms)> chapters = [];
    private readonly List<(uint Ms, byte[] Bytes)> segments = [];
    internal void Chapter(uint type, uint ms) => chapters.Add((type, ms));
    internal void Add(ushort opcode, ushort length, uint ms, uint actor, Fill fill)
    {
        var bytes = new byte[12 + length];
        BinaryPrimitives.WriteUInt16LittleEndian(bytes, opcode); BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(2), length);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(4), ms); BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(8), actor);
        fill(bytes.AsSpan(12)); segments.Add((ms, bytes));
    }
    internal void Rsv(string key, string value)
    {
        var text = Encoding.UTF8.GetBytes(value);
        Add(0xF001, (ushort)(52 + text.Length), 0, 0xE0000000, b => { BinaryPrimitives.WriteInt32LittleEndian(b, text.Length); Encoding.UTF8.GetBytes(key).CopyTo(b[4..]); text.CopyTo(b[52..]); });
    }
    internal byte[] Bytes()
    {
        var head = new byte[0x36C];
        "FFXIVREPLAY\0"u8.CopyTo(head); head[0x10] = 1; head[0x20] = 5;
        BinaryPrimitives.WriteInt32LittleEndian(head.AsSpan(0x68), chapters.Count);
        for (int i = 0; i < chapters.Count; i++) { BinaryPrimitives.WriteUInt32LittleEndian(head.AsSpan(0x6C + 12 * i), chapters[i].Type); BinaryPrimitives.WriteUInt32LittleEndian(head.AsSpan(0x74 + 12 * i), chapters[i].Ms); }
        return [.. head, .. segments.OrderBy(s => s.Ms).SelectMany(s => s.Bytes)];
    }
}
