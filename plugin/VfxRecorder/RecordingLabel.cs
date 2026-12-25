using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace VfxRecorder;

// 0.8.0 (S9): what a recording shows. Written next to the native index before recording starts, so
// even a take whose export fails can be told apart; the export tool names its files after it and puts
// them into 素材库/<group>/<name>. The same rules are checked in tools/graphics/recording_name.py.
internal sealed record RecordingLabel(string Name, string Group, EffectPreset Preset, string GameBuild, DateTimeOffset RecordedAt, string Root)
{
    internal const string Library = "素材库", Schema = "recording-label/1", Suffix = ".label.json";
    // Short enough for After Effects and Windows paths: the name occurs in the folder and in its files.
    internal const int MaxEffect = 24, MaxGroup = 20;
    private const string Forbidden = "<>:\"/\\|?*%", Shown = "＜＞：＂／＼｜？＊％";
    private static readonly string[] Devices = ["CON", "PRN", "AUX", "NUL",
        .. Enumerable.Range(1, 9).SelectMany(i => new[] { $"COM{i}", $"LPT{i}" })];

    internal static RecordingLabel Create(string root, EffectPreset preset, string gameBuild, DateTimeOffset now)
    {
        string group = Clean(preset.Group, MaxGroup, PresetLibrary.DefaultGroup);
        string name = Clean(preset.Name, MaxEffect, "特效") + now.ToString("_yyyyMMdd-HHmm", CultureInfo.InvariantCulture), free = name;
        for (int n = 2; Directory.Exists(Path.Combine(root, group, free)); n++)
            free = FormattableString.Invariant($"{name}-{n}");
        return new(free, group, preset, gameBuild, now, root);
    }

    internal string ExportFolder => Path.Combine(Root, Group, Name);

    // Where exports go: the folder the user chose, or 素材库 in the capture folder.
    internal static string LibraryFolder(string captureFolder, string? chosen) =>
        string.IsNullOrWhiteSpace(chosen) ? Path.Combine(captureFolder, Library) : chosen;

    internal const int MaxRoot = 120;   // leaves room for two names and a file below it

    // Why a folder cannot be the library, or null.
    internal static string? LibraryProblem(string folder, string? captureFolder)
    {
        if (!Path.IsPathFullyQualified(folder) || folder.StartsWith('\\')) return "请选本机某个盘里的文件夹。";
        folder = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));
        if (Path.GetPathRoot(folder) == folder) return "请选一个文件夹，不要直接选整个盘。";
        if (folder.Contains('%')) return "路径里不能有 % 符号，After Effects 的导入脚本会认错。";
        if (folder.Length > MaxRoot) return "这个路径太长了，请选离盘符近一点的文件夹。";
        if (captureFolder != null && string.Equals(folder, Path.TrimEndingDirectorySeparator(Path.GetFullPath(captureFolder)), StringComparison.OrdinalIgnoreCase))
            return "这里放的是原始数据，请另选一个文件夹，或点「恢复默认」。";
        // Deleting that take would take along whatever was recorded into it.
        for (string? at = folder; at != null; at = Path.GetDirectoryName(at))
            if (File.Exists(Path.Combine(at, "sequence.json"))) return $"「{Path.GetFileName(at)}」是一条录制的素材文件夹，请另选一个。";
        return null;
    }

    // Before a take: a library on a drive that is not there would only show after recording.
    internal static void RequireWritable(string root)
    {
        try
        {
            Directory.CreateDirectory(root);
            string probe = Path.Combine(root, $".vfxrecorder-{Guid.NewGuid():N}.tmp");
            using (new FileStream(probe, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose)) { }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            throw new InvalidDataException($"素材库的位置现在不能写入：{root}。请在「设置」里检查「素材库位置」。");
        }
    }

    internal void Write(string index, string requestToken)
    {
        var options = new JsonSerializerOptions { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping, WriteIndented = true };
        string target = index + Suffix, temp = target + ".tmp";   // never half a label under the real name
        File.WriteAllText(temp, JsonSerializer.Serialize(new
        {
            schema = Schema, name = Name, requestToken, recordedAt = RecordedAt.ToString("O", CultureInfo.InvariantCulture),
            gameBuild = GameBuild, preset = new { path = Preset.Path, name = Preset.Name, group = Preset.Group, parts = Preset.Parts },
        }, options), new UTF8Encoding(false));
        File.Move(temp, target, true);
    }

    // One readable file name part: reserved characters become their full-width forms, anything
    // invisible or private (the game's own icons too) becomes a space.
    internal static string Clean(string text, int limit, string fallback)
    {
        var result = new StringBuilder();
        var elements = StringInfo.GetTextElementEnumerator(text ?? "");
        while (elements.MoveNext())
        {
            string part = string.Concat(elements.GetTextElement().EnumerateRunes().Select(Map));
            if (part == " " && (result.Length == 0 || result[^1] == ' ')) continue;
            if (result.Length + part.Length > limit) break;
            result.Append(part);
        }
        string name = result.ToString().Trim(' ', '.');
        if (name.Length == 0) return fallback;
        return Devices.Contains(name.Split('.')[0].TrimEnd(), StringComparer.OrdinalIgnoreCase) ? "_" + name : name;
    }

    private static string Map(Rune rune)
    {
        int at = rune.IsBmp ? Forbidden.IndexOf((char)rune.Value) : -1;
        if (at >= 0) return Shown[at].ToString();
        return Rune.GetUnicodeCategory(rune) is UnicodeCategory.Control or UnicodeCategory.Format or UnicodeCategory.PrivateUse or
            UnicodeCategory.Surrogate or UnicodeCategory.OtherNotAssigned or UnicodeCategory.SpaceSeparator or
            UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator || rune == Rune.ReplacementChar ? " " : rune.ToString();
    }
}
