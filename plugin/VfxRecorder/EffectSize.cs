namespace VfxRecorder;

// M2: how large an effect is played. An area marker is made one metre in radius and enlarged by the game to
// the range of the action that uses it, so its size is that range in metres; for anything else it is a factor.
// Along the ground and upwards: effects are made with a height of their own (the plain circle is a
// fiftieth along the ground and ten times upwards), so the two are not one number.
internal readonly record struct EffectScale(double Ground, double Height)
{
    internal static readonly EffectScale One = new(1, 1);
}

internal static class EffectSize
{
    internal const double Least = 0.1, Most = 100;

    // Shapes (Action.CastType) whose size is one radius: circles, cones and rings. Lines and crosses also
    // have a width, which a single number cannot say.
    internal static bool OneRadius(int shape) => shape is 1 or 2 or 3 or 5 or 7 or 10 or 13;

    internal static double? Valid(double? size) => size is { } s && double.IsFinite(s) && s is >= Least and <= Most ? Math.Round(s, 2) : null;

    // Ranges by how many actions use the marker with them, the usual one first. Empty when any
    // action uses it as a line: then no radius is suggested.
    internal static (int Range, int Actions)[] Ranges(IEnumerable<(int Range, int Shape)> uses)
    {
        var list = uses.Where(u => u.Range > 0).ToList();
        if (list.Count == 0 || list.Count(u => !OneRadius(u.Shape)) * 2 > list.Count) return [];
        return list.Where(u => OneRadius(u.Shape)).GroupBy(u => u.Range).Select(g => (g.Key, g.Count()))
            .OrderByDescending(r => r.Item2).ThenBy(r => r.Key).ToArray();
    }
}
