using ReplayList;

namespace VfxRecorder;

// R7: a duty recording as a list to pick presets from. What is read and how presets are made of it is
// shared with tools/replay-list. Only files are read, never the game's memory.
internal sealed record ReplayFileInfo(string File, DateTime At, long Bytes, ushort Duty);

// One line. Without an entry it cannot become a preset, and Info says why.
internal sealed record ReplayRow(string Kind, string Name, PresetEntry? Entry, int Count, string First, string Info, string Detail)
{
    internal string Search { get; } = (Name + "\n" + Detail).ToLowerInvariant();
}

internal sealed record ReplayResult(string Duty, DateTime Date, int Pulls, ReplayRow[] Rows, string[] Problems)
{
    internal string[] Kinds { get; } = Rows.Select(r => r.Kind).Distinct().ToArray();
}

internal static class ReplayPick
{
    internal const int Listed = 30;
    private const long MinBytes = 1_000_000, MaxBytes = 1L << 30;
    private const int UsesShown = 12;

    // The Chinese client keeps its recordings inside the game folder, the others in the documents.
    internal static string? Folder(string game, string documents) => new[] { game, documents }
        .Select(root => Path.Combine(root, "My Games", "FINAL FANTASY XIV - A Realm Reborn", "replay")).FirstOrDefault(Directory.Exists);

    internal static ReplayFileInfo[] Recent(string folder)
    {
        var found = new List<ReplayFileInfo>();
        foreach (var f in new DirectoryInfo(folder).EnumerateFiles("*.dat", SearchOption.AllDirectories).Where(f => f.Length > MinBytes).OrderByDescending(f => f.LastWriteTime))
        {
            try { if (Describe(f.FullName) is { } info) found.Add(info); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }   // one being written, or gone since
            if (found.Count == Listed) break;
        }
        return found.ToArray();
    }

    internal static ReplayFileInfo? Describe(string file)
    {
        using var stream = Open(file);
        var head = new byte[0x40];
        int read = stream.ReadAtLeast(head, head.Length, false);
        return ReplayFile.ReadHeader(head.AsSpan(0, read)) is { } h ? new(file, File.GetLastWriteTime(file), stream.Length, h.Duty) : null;
    }

    internal static byte[] Load(string file)
    {
        using var stream = Open(file);
        if (stream.Length > MaxBytes) throw new InvalidDataException("录像文件超过 1 GB，没有读取。");
        var bytes = new byte[stream.Length];
        int read = stream.ReadAtLeast(bytes, bytes.Length, false);
        return read == bytes.Length ? bytes : bytes[..read];
    }

    private static FileStream Open(string file) => new(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);

    internal static ReplayResult Read(byte[] data, IGameTables tables, Func<ushort, string> dutyName, DateTime date, CancellationToken token)
    {
        var replay = new ReplayFile(data);
        token.ThrowIfCancellationRequested();
        var report = EffectList.Read(replay, tables);
        token.ThrowIfCancellationRequested();
        string duty = dutyName(replay.Duty);
        PresetMaker.Fill(report, tables, Source(duty, date));
        return new(duty, date, report.Attempts.Count(a => a.Pull != null), Rows(report), report.Problems);
    }

    // As the list on the web page says it.
    internal static string Source(string duty, DateTime date) => $"来自 {date:yyyy-MM-dd} 的{duty}录像。";

    private static ReplayRow[] Rows(Report report)
    {
        var rows = new List<ReplayRow>();
        var pulls = report.Attempts.Where(a => a.Pull != null).Select(a => a.Number).ToList();
        string When(Use u) => $"{(pulls.IndexOf(u.Attempt) is >= 0 and var i ? $"第 {i + 1} 次" : "开怪前")} {Clock(u.Seconds)}";
        bool setsDone = false;
        void AddSets()
        {
            if (setsDone) return;
            setsDone = true;
            // A stage of one part is that part's own line.
            foreach (var set in report.Sets.Where(s => s.Preset != null))
                rows.Add(new(EffectList.Scene, set.Preset!.Name, set.Preset, 0, "", $"{set.Parts.Count} 个部件一起放", set.Preset.Note));
        }
        foreach (var e in report.Effects)
        {
            if (e.Kind == EffectList.Scene) AddSets();
            string stem = Path.GetFileNameWithoutExtension(e.Path);
            string info = e.Missing ? "文件已不在" : e.Preset == null ? "不能做成预设"
                : e.Kind == EffectList.Area ? string.Join("；", e.Skills.Select(s => Shape(s.Shape, s.Range, s.Width)).Where(s => s != "").Distinct().Take(3)) : "";
            var detail = new List<string> { e.Path };
            if (e.Preset != null) detail.Add(e.Preset.Note);
            detail.AddRange(e.Uses.Take(UsesShown).Select(u => When(u) + (u.X != null ? FormattableString.Invariant($"  位置 {u.X}, {u.Z}") : "")));
            if (e.Uses.Count > UsesShown) detail.Add($"……共 {e.Uses.Count} 次");
            rows.Add(new(e.Kind, e.Preset?.Name ?? stem, e.Preset, e.Uses.Count, e.Uses.Count > 0 ? When(e.Uses[0]) : "", info, string.Join("\n", detail)));
        }
        return rows.ToArray();
    }

    internal static string Clock(double seconds)
    {
        int tenths = (int)Math.Round(Math.Abs(seconds) * 10);
        return $"{(seconds < 0 && tenths > 0 ? "-" : "")}{tenths / 600}:{tenths % 600 / 10:00}.{tenths % 10}";
    }

    internal static string Shape(int shape, int range, int width) => range <= 0 ? "" : shape switch
    {
        4 or 8 or 12 => $"直线 {range} × {width} 米", 11 => $"十字 {range} × {width} 米", 3 or 13 => $"扇形 {range} 米",
        10 => $"环形 外径 {range} 米", 2 or 5 or 7 => $"圆形 半径 {range} 米", _ => "",
    };

    internal static EffectPreset ToPreset(PresetEntry e, string group) =>
        new(e.Path, e.Name, e.Note, group) { Spawn = e.Spawn, Size = e.Size, Width = e.Width, Parts = e.Parts };
}
