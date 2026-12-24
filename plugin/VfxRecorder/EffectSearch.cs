namespace VfxRecorder;

// Every word has to be somewhere in the name, the note, the group or a path. In any order.
internal static class EffectSearch
{
    internal static bool Matches(EffectPreset preset, string search)
    {
        foreach (string word in search.Split(' ', '　').Where(w => w.Length > 0))
            if (!Has(preset.Name, word) && !Has(preset.Note, word) && !Has(preset.Group, word) && !Has(preset.Path, word) &&
                preset.Parts?.Any(p => Has(p.Path, word)) != true) return false;
        return true;
    }

    private static bool Has(string text, string word) => text.Contains(word, StringComparison.CurrentCultureIgnoreCase);
}
