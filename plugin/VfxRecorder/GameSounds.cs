using Lumina;
using Lumina.Data;
using Lumina.Excel.Sheets;

namespace VfxRecorder;

// R8: the game's files for SoundExport, on another thread, with a reader of its own. Which animation plays an
// effect stands nowhere: all of them are read once (a few seconds) and kept until the plugin ends.
internal sealed class GameSounds : ISoundSource, IDisposable
{
    private readonly GameData game;
    private static readonly object Sync = new();
    private static Dictionary<string, List<(string, SoundCue[])>>? index;

    internal GameSounds(string sqpack) =>
        game = new(sqpack, new LuminaOptions { PanicOnSheetChecksumMismatch = false, DefaultExcelLanguage = Language.None });

    public void Dispose() => ((object)game as IDisposable)?.Dispose();

    public byte[]? Data(string path) => game.FileExists(path) ? game.GetFile(path)?.Data : null;

    public IReadOnlyList<(string Animation, SoundCue[] Cues)> Animations(string effect)
    {
        lock (Sync) index ??= Build();
        return index.TryGetValue(effect.ToLowerInvariant(), out var found) ? found : [];
    }

    private Dictionary<string, List<(string, SoundCue[])>> Build()
    {
        const string slot = "[SKL_ID]";
        var found = new Dictionary<string, List<(string, SoundCue[])>>(StringComparer.Ordinal);
        var skeletons = game.GetExcelSheet<ModelChara>()!.Where(m => m.Type is 2 or 3).Select(m => $"{(m.Type == 2 ? 'd' : 'm')}{m.Model:D4}").Distinct().ToArray();
        foreach (string key in game.GetExcelSheet<ActionTimeline>()!.Select(a => a.Key.ExtractText()).Where(k => k.Length > 0).Distinct())
            foreach (string skeleton in key.Contains(slot) ? skeletons : [""])
            {
                string name = key.Replace(slot, skeleton);
                if (Data($"chara/action/{name}.tmb") is not { } data) continue;
                PlayedEffect[] played;
                try { played = EffectSound.OfAnimation(data); }
                catch (Exception e) when (e is ArgumentException or OverflowException) { continue; }   // one odd file is not worth the rest
                foreach (var effect in played.DistinctBy(p => p.Path))
                {
                    if (!found.TryGetValue(effect.Path, out var uses)) found[effect.Path] = uses = [];
                    if (uses.Count < 64) uses.Add((name[(name.LastIndexOf('/') + 1)..], effect.Cues));
                }
            }
        return found;
    }
}
