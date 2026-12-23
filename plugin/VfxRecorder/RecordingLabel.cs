using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace VfxRecorder;

// 0.8.0 (S9): what a recording shows. Written next to the native index before recording starts, so
// even a take whose export fails can be told apart; the export tool names its files after it and puts
// them into 素材库/<group>/<name>. The same rules are checked in tools/graphics/recording_name.py.
internal sealed record RecordingLabel(string Name, string Group, EffectPreset Preset, string GameBuild, DateTimeOffset RecordedAt)
{
    internal const string Library = "素材库", Schema = "recording-label/1", Suffix = ".label.json";
    // Short enough for After Effects and Windows paths: the name occurs in the folder and in its files.
    internal const int MaxEffect = 24, MaxGroup = 20;
    private const string Forbidden = "<>:\"/\\|?*%", Shown = "＜＞：＂／＼｜？＊％";
    private static readonly string[] Devices = ["CON", "PRN", "AUX", "NUL",
        .. Enumerable.Range(1, 9).SelectMany(i => new[] { $"COM{i}", $"LPT{i}" })];

    internal static RecordingLabel Create(string captureFolder, EffectPreset preset, string gameBuild, DateTimeOffset now)
    {
        string group = Clean(preset.Group, MaxGroup, PresetLibrary.DefaultGroup);
        string name = Clean(preset.Name, MaxEffect, "特效") + now.ToString("_yyyyMMdd-HHmm", CultureInfo.InvariantCulture), free = name;
        for (int n = 2; Directory.Exists(Path.Combine(captureFolder, Library, group, free)); n++)
            free = FormattableString.Invariant($"{name}-{n}");
        return new(free, group, preset, gameBuild, now);
    }

    internal string ExportFolder(string captureFolder) => Path.Combine(captureFolder, Library, Group, Name);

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
