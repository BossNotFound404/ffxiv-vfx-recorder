using System.Numerics;
using System.Text.Json;

namespace VfxRecorder;

// R3c: where the camera was when an effect was last played, kept so that a batch can put it back.
// Everything is relative to the character, who carries or stands at the effect: a view taken
// anywhere holds anywhere. Angles are radians, as in the game's camera.
internal sealed record CameraView(bool Free, float[] Offset, float DirH, float DirV, float FoV, float Distance,
    float Reach, int Width, int Height, float[][] Points, DateTime Taken)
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
        return new(free, [offset.X, offset.Y, offset.Z], Wrap(dirH - facing), dirV, fov, distance, reach, width, height, points.Select(Point).ToArray(), taken);
    }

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
            worst = Math.Max(worst, Vector2.Distance(screen, new(p[3] * height + width / 2f, p[4] * height + height / 2f)));
        }
        return seen < 3 || !float.IsFinite(worst) ? null : worst;
    }

    // At the character.
    internal float MetresHigh => 2 * Reach * MathF.Tan(FoV / 2);
    internal string Coverage => FormattableString.Invariant($"{MetresHigh * Width / Height:0.#}×{MetresHigh:0.#} 米");
    internal float PixelsPerMetre => Height / MetresHigh;

    internal bool SameAs(CameraView o) => Free == o.Free && Width == o.Width && Height == o.Height && Math.Abs(FoV - o.FoV) < 1e-4f &&
        Math.Abs(Wrap(DirH - o.DirH)) < 2e-4f && Math.Abs(DirV - o.DirV) < 2e-4f && Math.Abs(Distance - o.Distance) < 2e-3f &&
        Offset.Zip(o.Offset).All(p => Math.Abs(p.First - p.Second) < 2e-3f);

    internal bool Valid => Offset is { Length: 3 } && Points is { Length: >= 3 } && Points.All(p => p is { Length: 5 } && p.All(float.IsFinite)) &&
        Offset.All(float.IsFinite) && float.IsFinite(DirH) && float.IsFinite(DirV) && Math.Abs(DirV) <= MathF.PI / 2 &&
        FoV is > 0.01f and < MathF.PI && Distance is >= 0 and < 1000 && Reach is > 0 and < 10_000 && Width > 0 && Height > 0;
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
