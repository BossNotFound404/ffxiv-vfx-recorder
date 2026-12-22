using System.Buffers.Binary;

namespace VfxRecorder;

// M2: how large an effect is played. An area marker is made at a size of one and enlarged by the game to the
// action that uses it: circles, cones and rings by their radius, lines by half their width and their length.
// Anything else keeps its own size, with a factor.
internal readonly record struct EffectScale(double X, double Y, double Z)
{
    internal static readonly EffectScale One = new(1, 1, 1);

    // The scale the effect's own file starts from (Revised Scale in VFXEditor).
    internal static EffectScale FromEffect(ReadOnlySpan<byte> avfx)
    {
        int offset = 0;
        var root = AvfxChunks.Read(avfx, ref offset, out uint tag);
        if (tag != 0x41564658) throw new InvalidDataException("文件不是 AVFX。");
        var scale = One;
        for (offset = 0; offset < root.Length;)
        {
            var field = AvfxChunks.Read(root, ref offset, out tag);
            if (field.Length != sizeof(float)) continue;
            double value = BinaryPrimitives.ReadSingleLittleEndian(field);
            if (tag == 0x52765378) scale = scale with { X = value };        // RvSx
            else if (tag == 0x52765379) scale = scale with { Y = value };   // RvSy
            else if (tag == 0x5276537A) scale = scale with { Z = value };   // RvSz
        }
        return scale;
    }
}

// Size is the radius of a round marker, the length of a line, or a factor. Only lines have a width.
internal readonly record struct EffectDimensions(double Size, double? Width, double Height)
{
    internal EffectScale Scale => new(Width is { } w ? w / 2 : Size, Height, Size);
}

internal enum MarkerShape { Round, Line, Cross }

internal readonly record struct Reach(int Range, int Width, int Actions);

// FreeHeight: the game does not hold this marker's height (Omen.RestrictYScale is off). By how much it
// then grows is not known.
// MadeHeight: what brings the marker back to the proportions it was made in, where the file tells.
internal sealed record MarkerInfo(MarkerShape Shape, Reach[] Usual, bool FreeHeight, double? MadeHeight = null)
{
    internal bool HasWidth => Shape != MarkerShape.Round;
}

internal static class EffectSize
{
    internal const double Least = 0.1, Most = 200;

    // Shapes (Action.CastType) whose size is one radius: circles, cones and rings.
    private static bool IsRound(int shape) => shape is 1 or 2 or 3 or 5 or 7 or 10 or 13;
    private static bool IsLine(int shape) => shape is 4 or 8 or 12;

    internal static double? Valid(double? size) => size is { } s && double.IsFinite(s) && s is >= Least and <= Most ? Math.Round(s, 2) : null;

    // What the actions enlarge a marker to, the usual one first. Nothing is suggested for a cross, whose file
    // is a single bar the game puts together, nor from a charge (8), which is as long as the way to its target.
    internal static MarkerInfo Read(IEnumerable<(int Range, int Shape, int Width)> uses, bool freeHeight)
    {
        var list = uses.Where(u => Valid(u.Range) != null).ToList();
        int round = list.Count(u => IsRound(u.Shape)), line = list.Count(u => IsLine(u.Shape)), cross = list.Count(u => u.Shape == 11);
        var shape = line + cross <= round ? MarkerShape.Round : line >= cross ? MarkerShape.Line : MarkerShape.Cross;
        var fitting = shape switch
        {
            MarkerShape.Round when round * 2 >= list.Count => list.Where(u => IsRound(u.Shape)).Select(u => (u.Range, Width: 0)),
            MarkerShape.Line => list.Where(u => u.Shape is 4 or 12 && Valid(u.Width) != null).Select(u => (u.Range, u.Width)),
            _ => [],
        };
        return new(shape, fitting.GroupBy(u => u).Select(g => new Reach(g.Key.Range, g.Key.Width, g.Count()))
            .OrderByDescending(r => r.Actions).ThenBy(r => r.Range).ThenBy(r => r.Width).ToArray(), freeHeight);
    }

    // Some markers are made as large as the action and made small in the file, for the game to undo. When the
    // file undoes one of the actions along the ground, it says how much it expects upwards as well.
    internal static double? MadeHeight(MarkerInfo marker, EffectScale file)
    {
        static bool Undoes(double factor, double by) => Math.Abs(factor * by - 1) < 0.05;
        if (file.Y > 1) return null;   // made taller on purpose, as the plain circle: nothing to undo
        return marker.Usual.Any(u => new EffectDimensions(u.Range, marker.HasWidth ? u.Width : null, 1).Scale is var s && Undoes(file.X, s.X) && Undoes(file.Z, s.Z))
            ? Valid(1 / file.Y) : null;
    }

    // marker is null for what is not an area marker.
    internal static EffectDimensions For(MarkerInfo? marker, double? size, double? width, double? height)
    {
        if (marker == null) return new(size ?? 1, null, height ?? size ?? 1);
        double tall = height ?? marker.MadeHeight ?? 1;
        Reach? usual = marker.Usual is [var first, ..] ? first : null;
        if (!marker.HasWidth) return new(size ?? usual?.Range ?? 1, null, tall);
        // A length without a width was kept before lines had one: it is not a choice.
        return width is { } w && size is { } s ? new(s, w, tall) : new(usual?.Range ?? 1, usual?.Width ?? 2, tall);
    }
}
