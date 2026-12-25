namespace VfxRecorder;

// M2: how large an effect is played. An area marker is made at a size of one and enlarged by the game to the
// action that uses it: circles, cones and rings by their radius, lines by half their width and their length.
// Anything else keeps its own size, with a factor.
internal readonly record struct EffectScale(double X, double Y, double Z)
{
    internal static readonly EffectScale One = new(1, 1, 1);
}

// Size is the radius of a round marker, the length of a line, or a factor. Only lines have a width.
internal readonly record struct EffectDimensions(double Size, double? Width, double Height)
{
    internal EffectScale Scale => new(Width is { } w ? w / 2 : Size, Height, Size);
}

internal enum MarkerShape { Round, Line, Cross }

internal readonly record struct Reach(int Range, int Width, int Actions);

// How tall the game makes an area marker, as its own code does (client 2026.11.25, where a cast puts the marker
// down): as tall as it is wide; one that is held (Omen.RestrictYScale) no less than 1 and no more than 4, times
// 1.8; and never above the row's own limit. On uneven ground the game makes it taller still, which is left out.
internal readonly record struct MarkerHeight(bool Held, int Limit = 0)
{
    internal double For(double across)
    {
        double tall = Held ? Math.Clamp(across, 1, 4) * 1.8 : across;
        return Math.Round(Limit > 0 ? Math.Min(Limit, tall) : tall, 2);
    }

    // One file can stand in several rows: the one most actions use counts.
    internal static MarkerHeight Of(IEnumerable<(MarkerHeight Height, int Actions)> rows) => rows.MaxBy(r => r.Actions).Height;
}

internal sealed record MarkerInfo(MarkerShape Shape, Reach[] Usual, MarkerHeight Height)
{
    internal bool HasWidth => Shape != MarkerShape.Round;
    // The file of a cross is one bar, which the game puts down twice, the second time a quarter turned.
    internal float[] Turns => Shape == MarkerShape.Cross ? [0, MathF.PI / 2] : [0];
}

internal static class EffectSize
{
    internal const double Least = 0.1, Most = 200;

    // Shapes (Action.CastType) whose size is one radius: circles, cones and rings.
    private static bool IsRound(int shape) => shape is 1 or 2 or 3 or 5 or 7 or 10 or 13;
    private static bool IsLine(int shape) => shape is 4 or 8 or 12;

    internal static double? Valid(double? size) => size is { } s && double.IsFinite(s) && s is >= Least and <= Most ? Math.Round(s, 2) : null;

    // The shape of an action, unless the row of its marker (Omen.Type) has one of its own, as in the game.
    internal static int ShapeOf(int marker, int action) => marker != 0 ? marker : action;

    // What the actions enlarge a marker to, the usual one first. The bars of a cross are as long as its range on
    // either side. Nothing is suggested from a charge (8), which is as long as the way to its target.
    internal static MarkerInfo Read(IEnumerable<(int Range, int Shape, int Width)> uses, MarkerHeight height)
    {
        var list = uses.Where(u => Valid(u.Range) != null).ToList();
        int round = list.Count(u => IsRound(u.Shape)), line = list.Count(u => IsLine(u.Shape)), cross = list.Count(u => u.Shape == 11);
        var shape = line + cross <= round ? MarkerShape.Round : line >= cross ? MarkerShape.Line : MarkerShape.Cross;
        var fitting = shape switch
        {
            MarkerShape.Round when round * 2 >= list.Count => list.Where(u => IsRound(u.Shape)).Select(u => (u.Range, Width: 0)),
            MarkerShape.Line => list.Where(u => u.Shape is 4 or 12 && Valid(u.Width) != null).Select(u => (u.Range, u.Width)),
            MarkerShape.Cross => list.Where(u => u.Shape == 11 && Valid(u.Width) != null).Select(u => (u.Range, u.Width)),
            _ => [],
        };
        return new(shape, fitting.GroupBy(u => u).Select(g => new Reach(g.Key.Range, g.Key.Width, g.Count()))
            .OrderByDescending(r => r.Actions).ThenBy(r => r.Range).ThenBy(r => r.Width).ToArray(), height);
    }

    // marker is null for what is not an area marker.
    internal static EffectDimensions For(MarkerInfo? marker, double? size, double? width, double? height)
    {
        if (marker == null) return new(size ?? 1, null, height ?? size ?? 1);
        Reach? usual = marker.Usual is [var first, ..] ? first : null;
        // A length without a width was kept before lines had one: it is not a choice.
        var flat = !marker.HasWidth ? new EffectDimensions(size ?? usual?.Range ?? 1, null, 1)
            : width is { } w && size is { } s ? new(s, w, 1) : new(usual?.Range ?? 1, usual?.Width ?? 2, 1);
        return flat with { Height = height ?? marker.Height.For(flat.Scale.X) };
    }
}
