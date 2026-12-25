using ReplayList;

namespace VfxRecorder;

// One scene file (.sgb): the effects and sounds placed in it, and the stages that start and stop them.
internal sealed record SoundScene(string Name, IReadOnlyDictionary<uint, string> Effects, IReadOnlyDictionary<uint, string> Sounds, IReadOnlyList<StageTimeline> Timelines);
// Later: what is heard when the effect goes away or changes, told from the beginning of that stage.
internal sealed record SceneWay(string From, SoundCue[] Cues, bool Later);

// R8b: which sounds of a scene belong to an effect placed in it: those of the stages that show it, and
// those no stage touches, which always play. Knows nothing of the game.
internal static class SceneSound
{
    internal const string Place = "机关";

    // Several effects are a set, played at once: only stages that show all of them count.
    internal static List<SceneWay> Of(IReadOnlyList<string> effects, IReadOnlyList<SoundScene> scenes)
    {
        var ways = new List<SceneWay>();
        foreach (var scene in scenes)
        {
            var own = scene.Effects.Where(e => effects.Contains(e.Value, StringComparer.OrdinalIgnoreCase)).ToDictionary(e => e.Key, e => e.Value.ToLowerInvariant());
            if (own.Values.Distinct().Count() < effects.Select(e => e.ToLowerInvariant()).Distinct().Count()) continue;
            var touched = scene.Timelines.SelectMany(t => t.Commands).Select(c => c.Object).ToHashSet();
            var always = scene.Sounds.Where(s => !touched.Contains(s.Key)).Select(s => new SoundCue(s.Value.ToLowerInvariant(), 0, 0) { Placed = true }).Distinct().ToArray();
            var staged = own.GroupBy(e => e.Value).Where(g => g.All(e => touched.Contains(e.Key))).Select(g => g.Key).ToArray();
            if (staged.Length == 0 && always.Length > 0) ways.Add(new($"{Place} {scene.Name}", always, false));
            if (staged.Length == 0) continue;
            foreach (var stage in scene.Timelines)
            {
                var shown = stage.Commands.Where(c => c.Action == StageAction.Show && own.ContainsKey(c.Object)).ToArray();
                bool shows = staged.All(e => shown.Any(c => own[c.Object] == e));
                bool leaves = shown.Length == 0 && stage.Commands.Any(c => c.Action is StageAction.Fade or StageAction.Switch && own.ContainsKey(c.Object));
                if (!shows && !leaves) continue;
                int zero = shows ? shown.Min(c => c.Frame) : 0;
                var cues = Cues(scene, stage, zero).Concat(shows ? always : []).Distinct().ToArray();
                if (cues.Length > 0) ways.Add(new($"{Place} {scene.Name} 的阶段 {stage.Name}", cues, leaves));
            }
        }
        var heard = Different(ways.Where(w => !w.Later));
        var known = heard.SelectMany(w => w.Cues).Select(c => c.File).ToHashSet();
        return [.. heard, .. Different(ways.Where(w => w.Later).Select(w => w with { Cues = w.Cues.Where(c => !known.Contains(c.File)).ToArray() }).Where(w => w.Cues.Length > 0))];
    }

    private static IEnumerable<SoundCue> Cues(SoundScene scene, StageTimeline stage, int zero)
    {
        foreach (var on in stage.Commands.Where(c => c.Action == StageAction.Sound && scene.Sounds.ContainsKey(c.Object)))
        {
            var off = stage.Commands.Where(c => c.Action == StageAction.Quiet && c.Object == on.Object && c.Frame > on.Frame).MinBy(c => c.Frame);
            yield return new(scene.Sounds[on.Object].ToLowerInvariant(), 0, (on.Frame - zero) / SceneStages.FramesPerSecond)
            {
                Placed = true, FadeIn = on.Fade, FadeOut = off?.Fade ?? 0, Stop = off == null ? null : (off.Frame - on.Frame) / SceneStages.FramesPerSecond,
            };
        }
    }

    // Stages often come twice, as a state and as the way into it: the same sounds, only faded in or stopped
    // otherwise. The one that is heard longest and at once stands for all; one that lacks a sound of another goes.
    private static List<SceneWay> Different(IEnumerable<SceneWay> ways)
    {
        static HashSet<(string, double)> Key(SceneWay way) => way.Cues.Select(c => (c.File, Math.Round(c.Start, 2))).ToHashSet();
        var groups = ways.GroupBy(Key, HashSet<(string, double)>.CreateSetComparer()).ToList();
        return groups.Where(g => !groups.Any(o => g.Key.IsProperSubsetOf(o.Key)))
            .Select(g => g.OrderByDescending(w => w.Cues.Min(c => c.Stop ?? double.MaxValue)).ThenBy(w => w.Cues.Max(c => c.FadeIn)).First()).ToList();
    }
}
