using System.Numerics;
using System.Text.Json;

namespace VfxRecorder;

// R3c: where the camera was when an effect was last played, kept so that a batch can put it back.
// Everything is relative to the character, who carries or stands at the effect: a view taken
// anywhere holds anywhere. Angles are radians, as in the game's camera.
// Ground: how high the character stood (R3k), since the floor cuts an effect played on it. Null in older views.
// Place, Facing: where the character stood altogether (R9e). Kept for scenes where that matters; a batch goes by Ground alone.
internal sealed record CameraView(bool Free, float[] Offset, float DirH, float DirV, float FoV, float Distance,
    float Reach, int Width, int Height, float[][] Points, DateTime Taken, float? Ground = null,
    float[]? Place = null, float? Facing = null)
{
    internal const float PixelTolerance = 2;

    // Turning by the angle the game uses for characters and cameras alike.
    internal static Vector3 Turn(Vector3 v, float angle)
    {
        var (sin, cos) = MathF.SinCos(angle);
        return new(v.X * cos + v.Z * sin, v.Y, v.Z * cos - v.X * sin);
    }

    internal static float Wrap(float angle) => MathF.IEEERemainder(angle, MathF.Tau);

    internal static CameraView Take(bool free, Vector3 camera, float dirH, float dirV, float fov, float distance, float reach,
        Vector3 player, float facing, int width, int height, IEnumerable<(Vector3 World, Vector2 Screen)> points, DateTime taken)
    {
        // Heights of the picture from its middle: the same at every resolution.
        float[] Point((Vector3 World, Vector2 Screen) p)
        {
            var local = Turn(p.World - player, -facing);
            return [local.X, local.Y, local.Z, (p.Screen.X - width / 2f) / height, (p.Screen.Y - height / 2f) / height];
        }
        var offset = Turn(camera - player, -facing);
        return new(free, [offset.X, offset.Y, offset.Z], Wrap(dirH - facing), dirV, fov, distance, reach, width, height, points.Select(Point).ToArray(), taken, player.Y,
            [player.X, player.Y, player.Z], Wrap(facing));
    }

    // How far above the character the effect has to be put to be as high as it was.
    internal float Lift(float height) => Ground is { } then && Math.Abs(then - height) > 0.05f ? then - height : 0;

    internal Vector3 Position(Vector3 player, float facing) => player + Turn(new(Offset[0], Offset[1], Offset[2]), facing);
    internal float Heading(float facing) => Wrap(DirH + facing);

    // How far the picture is from the recorded one, in pixels; null when it cannot be told.
    internal float? Error(Vector3 player, float facing, int width, int height, Func<Vector3, Vector2?> project)
    {
        float worst = 0;
        int seen = 0;
        foreach (var p in Points)
        {
            if (project(player + Turn(new(p[0], p[1], p[2]), facing)) is not { } screen) continue;
            seen++;
            var (x, y) = Expected(p);
            worst = Math.Max(worst, Vector2.Distance(screen, new(x * height + width / 2f, y * height + height / 2f)));
        }
        return seen < 3 || !float.IsFinite(worst) ? null : worst;
    }

    // The free camera is a plain pinhole, so its picture follows from its numbers. The points as they were
    // seen can date from a picture that was still zooming (R3d). The third-person camera also tilts.
    private (float X, float Y) Expected(float[] p)
    {
        if (!Free) return (p[3], p[4]);
        var (sinH, cosH) = MathF.SinCos(DirH);
        var (sinV, cosV) = MathF.SinCos(DirV);
        var d = new Vector3(p[0] - Offset[0], p[1] - Offset[1], p[2] - Offset[2]);
        float x = d.X * cosH - d.Z * sinH, along = d.X * sinH + d.Z * cosH;
        float depth = d.Y * sinV - along * cosV, up = d.Y * cosV + along * sinV, scale = 0.5f / MathF.Tan(FoV / 2);
        return depth <= 0 ? (float.NaN, float.NaN) : (x / depth * scale, -up / depth * scale);
    }

    internal CameraPose Pose(Vector3 player, float facing) => new(Position(player, facing), Heading(facing), DirV, FoV);

    // At the character.
    internal float MetresHigh => 2 * Reach * MathF.Tan(FoV / 2);
    internal string Coverage => FormattableString.Invariant($"{MetresHigh * Width / Height:0.#}×{MetresHigh:0.#} 米");
    internal float PixelsPerMetre => Height / MetresHigh;

    internal bool SameAs(CameraView o) => Free == o.Free && Width == o.Width && Height == o.Height && Math.Abs(FoV - o.FoV) < 1e-4f &&
        Math.Abs(Wrap(DirH - o.DirH)) < 2e-4f && Math.Abs(DirV - o.DirV) < 2e-4f && Math.Abs(Distance - o.Distance) < 2e-3f &&
        (Ground is { } a && o.Ground is { } b ? Math.Abs(a - b) < 0.05f : Ground == o.Ground) &&
        (Place is { } p && o.Place is { } q ? p.Zip(q).All(x => Math.Abs(x.First - x.Second) < 0.05f) : Place == o.Place) &&
        (Facing is { } f && o.Facing is { } g ? Math.Abs(Wrap(f - g)) < 0.01f : Facing == o.Facing) &&
        Offset.Zip(o.Offset).All(p => Math.Abs(p.First - p.Second) < 2e-3f);

    internal bool Valid => Offset is { Length: 3 } && Points is { Length: >= 3 } && Points.All(p => p is { Length: 5 } && p.All(float.IsFinite)) &&
        Offset.All(float.IsFinite) && float.IsFinite(DirH) && float.IsFinite(DirV) && Math.Abs(DirV) <= MathF.PI / 2 &&
        FoV is > 0.01f and < MathF.PI && Distance is >= 0 and < 1000 && Reach is > 0 and < 10_000 && Width > 0 && Height > 0 &&
        (Ground is not { } g || float.IsFinite(g) && Math.Abs(g) < 10_000) &&
        (Place == null || Place.Length == 3 && Place.All(p => float.IsFinite(p) && Math.Abs(p) < 10_000)) && (Facing is not { } f || float.IsFinite(f));
}

// R9d: how high the character stands during a batch. What lies in the scene is put at its height by itself;
// what hangs on the character needs the character there.
// What the game lets the camera do. A batch narrows it to hold the angle and gives it back at the end.
internal readonly record struct CameraLimits(float FoVMinimum, float FoVMaximum, float DirVMinimum, float DirVMaximum)
{
    internal enum Return { Now, Later, Never }

    // They belong to the camera they were read from. A free camera gives the game its own limits back when it
    // closes: nothing is left to do then. One opened since has kept the narrowed ones and brings them back: wait for that.
    internal static Return When(bool startedFree, bool? nowFree) =>
        nowFree == null ? Return.Later : nowFree == startedFree ? Return.Now : startedFree ? Return.Never : Return.Later;
}

internal sealed class BatchHeight(float home)
{
    private const float Same = 0.05f;

    internal float Home { get; private set; } = home;      // where the user left the character
    internal float Stand { get; private set; } = home;     // where the batch has put it

    // The character's height for the next effect, and how far above that the effect goes.
    internal (float Stand, float Lift) For(CameraView? view, bool canLift)
    {
        float lift = view?.Lift(Home) ?? 0;
        return canLift ? (Home, lift) : (Home + lift, 0);
    }

    internal void Put(float height) => Stand = height;

    // The user goes on from where the character is now. At the height of the batch it was only moved sideways.
    internal void Continue(float height)
    {
        if (Math.Abs(height - Stand) > Same) Home = height;
        Stand = height;
    }

    // Whether to put it back at the end: only what the batch itself has moved.
    internal bool Away(float height) => Math.Abs(Stand - Home) > Same && Math.Abs(height - Stand) <= Same;
}

internal readonly record struct CameraPose(Vector3 Position, float DirH, float DirV, float FoV)
{
    // What the picture was drawn with. Row vectors, as in the game.
    internal static CameraPose Drawn(Vector3 position, float[] view, float fov) =>
        new(position, MathF.Atan2(-view[8], view[0]), MathF.Atan2(-view[6], view[5]), fov);

    public override string ToString() => FormattableString.Invariant($"({Position.X:0.###}, {Position.Y:0.###}, {Position.Z:0.###}) H {DirH:0.#####} V {DirV:0.#####} FoV {FoV:0.#####}");
}

// Goes by the picture, since the game does not simply take what is written (seen in its log, R3e):
// - the heading is pulled back by up to pi/40 towards where it was, once per write, so a small turn may change
//   nothing at all. It is written that much too far, and then lands (R9c).
// - the game works the heading out again from two places a hair apart, so far from the middle of the map only
//   some headings exist: 0.3 degrees apart at 41 m, looking down. The nearest one is as good as it gets (R9c).
// - the angle of view glides to its value, by a quarter of a second for each e-fold. It only takes waiting.
// - the place of the free camera is taken as written. When it is elsewhere, a key moves it (R3f): it is put
//   back once it rests, and what never rests is no fault of the effect.
internal sealed class CameraAim
{
    internal const long LookMs = 100, HoldMs = 300, LimitMs = 10_000;
    internal const int Tries = 8;
    internal const float AngleTolerance = 3e-4f, ZoomTolerance = 5e-4f;
    // The place of the free camera and of the drawn one differ by a hand's breadth.
    internal const float PlaceTolerance = 0.2f;
    private const float StillTolerance = 0.005f;   // from one frame to the next
    private const float Pull = MathF.PI / 40, FreeReach = 0.06f, CoarsestHeading = 0.02f;
    private const float PixelsPerTurn = 3000;      // what a turn moves at the edge of the picture, per radian
    private readonly float headingTolerance;
    private readonly CameraPose wanted;
    private readonly bool free;
    private readonly long started;
    private long at, good = -1;
    private Vector3? place;
    private long movedAt = long.MinValue / 2;

    internal CameraAim(CameraPose wanted, bool free, long now) => (this.wanted, Command, this.free, started, at, headingTolerance) = (wanted, wanted, free, now, now, free ? NearestHeading(wanted) : AngleTolerance);

    private static float NearestHeading(CameraPose wanted)
    {
        float far = Math.Max(Math.Abs(wanted.Position.X), Math.Abs(wanted.Position.Z));
        float apart = (MathF.BitIncrement(far) - far) / (FreeReach * MathF.Cos(wanted.DirV));
        // Half way to the next one, and a little for rounding. Never so far that it would show.
        return Math.Clamp(0.6f * apart, AngleTolerance, CoarsestHeading);
    }

    internal CameraPose Command { get; private set; }
    internal int Written { get; private set; } = 1;
    // The last write is for the place alone: the same heading written again would turn the camera.
    internal bool PlaceOnly { get; private set; }
    // Which way it went by itself, in metres. Only told with Moving.
    internal float Rise { get; private set; }

    internal enum Result { Wait, Write, Done, Failed, Moving }

    internal Result Look(float? error, CameraPose? drawn, long now)
    {
        if (drawn is not { } seen) return now - started > LimitMs ? Result.Failed : Result.Wait;
        float heading = CameraView.Wrap(wanted.DirH - seen.DirH);
        // The third-person camera finds its own place, and tilts.
        float pitch = free ? wanted.DirV - seen.DirV : 0;
        bool placed = !free || Vector3.Distance(wanted.Position, seen.Position) <= PlaceTolerance;
        if (free && place is { } last && Vector3.Distance(last, seen.Position) > StillTolerance) (movedAt, Rise) = (now, seen.Position.Y - last.Y);
        place = seen.Position;
        bool moving = now - movedAt < LookMs;
        bool turned = Math.Abs(heading) <= headingTolerance && Math.Abs(pitch) <= AngleTolerance;
        bool zoomed = Math.Abs(seen.FoV / wanted.FoV - 1) <= ZoomTolerance;
        if (turned && placed && !moving && zoomed && error <= CameraView.PixelTolerance + (headingTolerance > AngleTolerance ? Math.Abs(heading) * PixelsPerTurn : 0))
        {
            if (good < 0) good = now;
            return now - good >= HoldMs ? Result.Done : Result.Wait;
        }
        good = -1;
        if (now - started > LimitMs) return moving || !placed ? Result.Moving : Result.Failed;
        if (turned && placed || moving || now - at < LookMs) return Result.Wait;
        if (Written >= Tries) return placed ? Result.Failed : Result.Moving;
        PlaceOnly = turned;
        // At least as far as the pull reaches, on the side it has to turn to.
        float further = CameraView.Wrap(Command.DirH + heading - wanted.DirH), side = heading < 0 ? -1 : 1;
        if (!turned) Command = Command with
        {
            DirH = Math.Abs(heading) <= AngleTolerance ? Command.DirH : CameraView.Wrap(wanted.DirH + side * Math.Max(side * further, Pull)), DirV = Math.Clamp(Command.DirV + pitch, -1.57f, 1.57f),
        };
        (at, Written) = (now, Written + 1);
        return Result.Write;
    }
}

// The last view of the last playback counts. One playback is one press of a play button, with all its rounds.
internal sealed class PreviewTracker
{
    internal const long StillMs = 500;
    private int playback = -1;
    private string path = "";
    private CameraView? latest;
    private long since;
    private bool saved, over;

    // What to save now, if anything. A view is null when it cannot be read.
    internal (string Path, CameraView View)? Observe(int playback, string? path, CameraView? view, long now)
    {
        if (path == null || playback != this.playback || path != this.path)
        {
            var last = Flush();
            (this.playback, this.path, latest, saved, over) = (path == null ? -1 : playback, path ?? "", null, false, false);
            if (last != null || path == null) return last;
        }
        if (view == null || over) return null;
        // Done with the free camera while the effect goes on: that is not a new choice of view.
        if (latest is { Free: true } && !view.Free) { over = true; return Flush(); }
        if (latest == null || !latest.SameAs(view)) (latest, since, saved) = (view, now, false);
        else if (!saved) latest = view;   // the picture settles after the numbers do
        return !saved && now - since >= StillMs ? Flush() : null;
    }

    private (string, CameraView)? Flush()
    {
        if (saved || latest == null) return null;
        saved = true;
        return (path, latest);
    }

    internal void Reset() => (playback, path, latest, saved, over) = (-1, "", null, false, false);
}

// A file of its own: the preset library is shared with others and read by older versions.
internal sealed class PreviewCameras
{
    internal const string FileName = "preview-cameras.json";
    private const int Version = 1;
    private sealed record Stored(int Version, Dictionary<string, CameraView> Cameras);
    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase, WriteIndented = true };

    private readonly string file;
    private Dictionary<string, CameraView> cameras = [];
    internal string? Notice { get; private set; }
    internal bool ReadOnly { get; private set; }

    internal PreviewCameras(string folder)
    {
        file = Path.Combine(folder, FileName);
        if (!File.Exists(file)) return;
        try
        {
            var stored = JsonSerializer.Deserialize<Stored>(File.ReadAllBytes(file), Json) ?? throw new InvalidDataException("文件是空的。");
            if (stored.Version > Version) { ReadOnly = true; Notice = "机位记录来自更新的版本，这一版不会读取或改动它。"; return; }
            cameras = (stored.Cameras ?? []).Where(c => c.Value is { Valid: true }).ToDictionary();
        }
        catch (Exception e) when (e is JsonException or InvalidDataException)
        {
            string aside = file + ".broken-" + DateTime.Now.ToString("yyyyMMdd-HHmmss");
            try { File.Move(file, aside); Notice = "机位记录读不出来，已另存为 " + Path.GetFileName(aside) + "，从空的开始。"; }
            catch (Exception) { ReadOnly = true; Notice = "机位记录读不出来，这次不会保存机位。"; }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { ReadOnly = true; Notice = "无法读取机位记录。" + e.Message; }
    }

    internal CameraView? Of(string path) => cameras.GetValueOrDefault(path);

    internal void Set(string path, CameraView? view)
    {
        if (ReadOnly || view is { Valid: false }) return;
        var next = new Dictionary<string, CameraView>(cameras);
        if (view == null) { if (!next.Remove(path)) return; }
        else next[path] = view;
        string temp = file + ".tmp";
        File.WriteAllBytes(temp, JsonSerializer.SerializeToUtf8Bytes(new Stored(Version, next), Json));
        File.Move(temp, file, true);
        cameras = next;
    }
}
