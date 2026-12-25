using Lumina;
using Lumina.Data;
using Lumina.Data.Files;
using Lumina.Data.Parsing.Layer;
using Lumina.Excel.Sheets;
using ReplayList;
using System.Text;
using System.Text.RegularExpressions;

namespace VfxRecorder;

// R8: the game's files for SoundExport, on another thread, with a reader of its own. Which animation plays an
// effect stands nowhere: all of them are read once (a few seconds) and kept until the plugin ends.
internal sealed partial class GameSounds : ISoundSource, IDisposable
{
    private readonly GameData game;
    private static readonly object Sync = new();
    private static Dictionary<string, List<AnimationUse>>? index;
    private static readonly Dictionary<string, SoundScene[]> areas = [];

    internal GameSounds(string sqpack) =>
        game = new(sqpack, new LuminaOptions { PanicOnSheetChecksumMismatch = false, DefaultExcelLanguage = Language.None });

    public void Dispose() => ((object)game as IDisposable)?.Dispose();

    public byte[]? Data(string path) => game.FileExists(path) ? game.GetFile(path)?.Data : null;

    public IReadOnlyList<AnimationUse> Animations(string effect)
    {
        lock (Sync) index ??= Build();
        return index.TryGetValue(effect.ToLowerInvariant(), out var found) ? found : [];
    }

    // An effect of the scenery lies with its area (bg/ex2/05_zon_z3/...), and so do the scenes that place it.
    public IReadOnlyList<SoundScene> Scenes(string effect)
    {
        string path = effect.ToLowerInvariant();
        string[] folders = path.Split('/');
        if (folders[0] is not ("bg" or "bgcommon") || folders.Length < 4) return [];
        string area = folders[0] == "bg" ? string.Join('/', folders[..3]) + "/" : "bgcommon/";
        lock (Sync)
        {
            if (!areas.TryGetValue(area, out var scenes)) scenes = areas[area] = ReadArea(area);
            return scenes.Where(s => s.Effects.Values.Contains(path, StringComparer.OrdinalIgnoreCase)).ToArray();
        }
    }

    private SoundScene[] ReadArea(string area)
    {
        var known = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var waiting = new Queue<string>();
        void Named(byte[] file)
        {
            foreach (Match name in SceneName().Matches(Encoding.Latin1.GetString(file)))
                if (name.Value.StartsWith(area, StringComparison.OrdinalIgnoreCase) && known.Add(name.Value)) waiting.Enqueue(name.Value);
        }
        if (area != "bgcommon/")
            foreach (string layout in game.GetExcelSheet<TerritoryType>()!.Select(t => "bg/" + t.Bg.ExtractText()).Where(b => b.StartsWith(area, StringComparison.OrdinalIgnoreCase)).Select(b => b[..b.LastIndexOf('/')]).Distinct())
                foreach (string part in new[] { "bg", "planmap", "planevent", "planlive", "planner", "vfx", "sound" })
                    if (Data($"{layout}/{part}.lgb") is { } file) Named(file);
        foreach (string path in game.GetExcelSheet<ExportedSG>()!.Select(s => s.SgbPath.ExtractText()))
            if (path.StartsWith(area, StringComparison.OrdinalIgnoreCase) && known.Add(path)) waiting.Enqueue(path);
        var scenes = new List<SoundScene>();
        while (waiting.TryDequeue(out string? path))
        {
            SgbFile? file;
            try { file = game.FileExists(path) ? game.GetFile<SgbFile>(path) : null; }
            catch (Exception e) when (e is not OutOfMemoryException) { continue; }   // a scene the library cannot read
            if (file == null) continue;
            Named(file.Data);
            var (effects, sounds) = (new Dictionary<uint, string>(), new Dictionary<uint, string>());
            foreach (var placed in file.LayerGroups.SelectMany(g => g.Layers).SelectMany(l => l.InstanceObjects))
                if (placed.Object is LayerCommon.VFXInstanceObject { AssetPath.Length: > 0 } effect) effects[placed.InstanceId] = effect.AssetPath;
                else if (placed.Object is LayerCommon.SoundInstanceObject { AssetPath.Length: > 0 } sound) sounds[placed.InstanceId] = sound.AssetPath;
            if (effects.Count > 0 && sounds.Count > 0) scenes.Add(new(SceneShort().Replace(path[(path.LastIndexOf('/') + 1)..], ""), effects, sounds, SceneStages.Read(file.Data)));
        }
        return scenes.ToArray();
    }

    [GeneratedRegex(@"[A-Za-z0-9_/]+\.sgb")]
    private static partial Regex SceneName();
    [GeneratedRegex(@"^sg[a-z]{2}_[a-z0-9]{4}_|\.sgb$")]
    private static partial Regex SceneShort();

    private Dictionary<string, List<AnimationUse>> Build()
    {
        const string slot = "[SKL_ID]";
        var found = new Dictionary<string, List<AnimationUse>>(StringComparer.Ordinal);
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
                    if (uses.Count < 64) uses.Add(new(name[(name.LastIndexOf('/') + 1)..], effect.Cues, played.Where(p => p.Path != effect.Path).Select(p => (p.Path, p.At - effect.At)).ToArray()));
                }
            }
        return found;
    }
}
