using System.Buffers.Binary;
using System.Text;
using System.Text.Json;
using ReplayList;

// Made-up recordings: no game and no real recording is needed.
const uint Player = 0x10AABBCC, Boss = 0x40000001, Pet = 0x40000002, PetsPet = 0x40000003;
const string PlayerName = "某位玩家";
int checks = 0;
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
        Control(start + 1000, 20, 0, 0); Control(start + 1100, 21, 0, 0);
        Control(start + 2000, 34, 3, 0); made.Add(control, 24, start + 2000, Player, b => { U16(b, 0, 34); U32(b, 4, 3); }); Control(start + 3000, 35, 0, 4);
    }
    var replay = new ReplayFile(made.Bytes());
    var map = PacketMap.Find(replay, new Fake());
    Check(map.Cast == cast && map.Spawn == spawn && map.Control == control && map.Results.SetEquals([result]), "按内容认出每种记录");
    var report = EffectList.Read(replay, new Fake());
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

    var cut = made.Bytes()[..^5];
    Check(!new ReplayFile(cut).Complete && EffectList.Read(new ReplayFile(cut), new Fake()).Problems.Any(p => p.Contains("不完整")), "断开的录像会说明");

    void Spawn(uint ms, uint id, uint owner) => made.Add(spawn, 656, ms, id, b => { U32(b, 64, 1000); U32(b, 68, 2000); U32(b, 84, owner); U16(b, 112, 333); });
    void Cast(uint ms, uint id, ushort action, float seconds) => made.Add(cast, 32, ms, id, b =>
    { U16(b, 0, action); BinaryPrimitives.WriteSingleLittleEndian(b[8..], seconds); U16(b, 24, Place(100)); U16(b, 28, Place(90)); });
    void Result(uint ms, uint id, uint action, uint target) => made.Add(result, 632, ms, id, b => { U32(b, 0, target); U32(b, 8, action); });
    void Control(uint ms, ushort what, uint a, uint c) => made.Add(control, 24, ms, Boss, b => { U16(b, 0, what); U32(b, 4, a); U32(b, 8, c); });
}

// Nothing to recognise: say so, and do not guess.
var empty = new Made(); empty.Add(1, 40, 5, Boss, _ => { });
var nothing = EffectList.Read(new ReplayFile(empty.Bytes()), new Fake());
Check(nothing.Effects.Length == 0 && nothing.Problems.Length == 3 && nothing.Attempts.Length == 1, "认不出时说明原因，不猜");
bool refused = false;
try { _ = new ReplayFile(new byte[2000]); } catch (InvalidDataException) { refused = true; }
Check(refused, "不是录像的文件被拒绝");
Console.WriteLine($"replay-list checks passed: {checks}");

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
