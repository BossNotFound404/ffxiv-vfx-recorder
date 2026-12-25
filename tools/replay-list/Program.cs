using System.Diagnostics;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using ReplayList;

Console.OutputEncoding = Encoding.UTF8;
string? game = null, output = null, presets = null, chosen = null;
bool open = true;
var owned = new HashSet<string>();
for (int i = 0; i < args.Length; i++)
{
    if (args[i] == "--game" && i + 1 < args.Length) game = args[++i];
    else if (args[i] == "--out" && i + 1 < args.Length) output = args[++i];
    else if (args[i] == "--presets" && i + 1 < args.Length) presets = args[++i];
    else if (args[i] == "--no-open") open = false;
    else chosen = args[i];
}
try { return Run(); }
catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException)
{
    Console.WriteLine("没有完成：" + e.Message);
    return Wait(1);
}

int Run()
{
    // The Chinese client keeps its recordings inside the game folder, so the game is found from the file.
    for (var d = chosen == null ? null : new FileInfo(chosen).Directory; game == null && d != null; d = d.Parent)
        if (Directory.Exists(Path.Combine(d.FullName, "sqpack"))) game = d.FullName;
    if (game == null || !Directory.Exists(Path.Combine(game, "sqpack")))
        throw new InvalidDataException("找不到游戏。请用 --game 指定装有 sqpack 的 game 文件夹。");
    Console.WriteLine("正在读取游戏数据…");
    var tables = new GameTables(Path.Combine(game, "sqpack"));
    chosen ??= Choose(tables);
    if (chosen == null) return 0;

    var file = new FileInfo(chosen);
    var watch = Stopwatch.StartNew();
    var replay = new ReplayFile(File.ReadAllBytes(file.FullName));
    var report = EffectList.Read(replay, tables);
    MarkPresets(report);
    string duty = tables.DutyName(replay.Duty), date = file.LastWriteTime.ToString("yyyy-MM-dd HH.mm");
    PresetMaker.Fill(report, tables, $"来自 {date[..10]} 的{duty}录像。");
    foreach (var set in report.Sets) set.InPresets = set.Preset is { } made && owned.Contains(made.Path);
    string folder = output ?? Path.Combine(AppContext.BaseDirectory, "回放清单");
    Directory.CreateDirectory(folder);
    string name = Safe($"{duty} {date}");
    var json = new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase, Encoder = JavaScriptEncoder.Default };
    string data = JsonSerializer.Serialize(new { schema = "replay-effect-list/1", duty, date, report.Build, report.Complete, report.Attempts, report.Problems, report.Effects, sets = report.Sets.Select(s => new { s.Group, s.Names, s.Parts, s.Before, s.InPresets, s.Preset, notes = PresetMaker.Caveats(s) }) }, json);
    using var template = new StreamReader(typeof(ReplayFile).Assembly.GetManifestResourceStream("page.html")!);
    string page = Path.Combine(folder, name + ".html");
    File.WriteAllText(page, template.ReadToEnd().Replace("/*DATA*/null", data), new UTF8Encoding(false));
    File.WriteAllText(Path.Combine(folder, name + ".json"), data, new UTF8Encoding(false));

    Console.WriteLine($"{duty}：{replay.Segments.Count} 条记录，{report.Attempts.Count(a => a.Pull != null)} 次开怪，{report.Effects.Length} 个特效，用时 {watch.Elapsed.TotalSeconds:0.0} 秒");
    foreach (var kind in report.Effects.GroupBy(e => e.Kind)) Console.WriteLine($"  {kind.Key} {kind.Count()} 个");
    if (report.Sets.Length > 0) Console.WriteLine($"  机关阶段 {report.Sets.Length} 个，其中 {report.Sets.Count(s => s.Preset != null)} 个能整套播放");
    foreach (var problem in report.Problems) Console.WriteLine("  注意：" + problem);
    Console.WriteLine("清单：" + page);
    if (open) Process.Start(new ProcessStartInfo(page) { UseShellExecute = true });
    return 0;
}

string? Choose(GameTables tables)
{
    string root = Path.Combine(game!, "My Games", "FINAL FANTASY XIV - A Realm Reborn", "replay");
    if (!Directory.Exists(root)) throw new InvalidDataException("没有找到录像文件夹。请把录像文件拖到程序上。");
    var list = new DirectoryInfo(root).EnumerateFiles("*.dat", SearchOption.AllDirectories).Where(f => f.Length > 1_000_000)
        .OrderByDescending(f => f.LastWriteTime).Take(30).ToList();
    if (list.Count == 0) throw new InvalidDataException("录像文件夹里没有大于 1 MB 的录像。");
    Console.WriteLine("最近的录像（太短的没有列出）：");
    for (int i = 0; i < list.Count; i++)
    {
        var head = new byte[0x40];
        using (var stream = list[i].OpenRead()) stream.ReadAtLeast(head, head.Length, false);
        if (ReplayFile.ReadHeader(head) is { } h) Console.WriteLine($"{i + 1,3}  {list[i].LastWriteTime:yyyy-MM-dd HH:mm}  {list[i].Length / 1048576.0,5:0.0} MB  {tables.DutyName(h.Duty)}");
    }
    Console.Write("输入编号后按回车（直接回车退出）：");
    return int.TryParse(Console.ReadLine(), out int n) && n >= 1 && n <= list.Count ? list[n - 1].FullName : null;
}

// The recorder's own list of presets, only read.
void MarkPresets(Report report)
{
    presets ??= new[] { "XIVLauncherCN", "XIVLauncher" }.Select(l => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), l, "pluginConfigs", "VfxRecorder", "effect-presets.json")).FirstOrDefault(File.Exists);
    if (presets == null || !File.Exists(presets)) return;
    try
    {
        using var document = JsonDocument.Parse(File.ReadAllBytes(presets));
        var known = document.RootElement.GetProperty("presets").EnumerateArray().Select(p => p.GetProperty("path").GetString()!).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var effect in report.Effects) effect.InPresets = known.Contains(effect.Path);
        owned = known;
    }
    catch (Exception e) when (e is JsonException or KeyNotFoundException or InvalidOperationException) { Console.WriteLine("  注意：没能读取预设库，清单里不标“已有预设”。"); }
}

static string Safe(string name) => string.Concat(name.Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c));

int Wait(int code)
{
    if (open && !Console.IsInputRedirected) { Console.Write("按回车关闭。"); Console.ReadLine(); }
    return code;
}
