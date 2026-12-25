using System.Numerics;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace VfxRecorder;

// M1: how a take was shot, in the game's own metres (one unit is one metre). Written next to the native
// index before the export, which turns it into 拍摄记录.json. Holds no character, server or account name.
// ViewProjection is what the game itself puts world points on the screen with.
internal sealed record ShotCamera(Vector3 Position, Vector3 LookAt, float[] ViewProjection, float[] View, float[] Projection, float FoV,
    float Aspect, float Near, float? Distance, float? DirH, float? DirV);
internal sealed record ShotActor(string Kind, Vector3 Position, float Rotation, float Radius);
internal sealed record ShotEffect(Vector3 Position, Quaternion Rotation, Vector3 Scale);
internal sealed record ShotAnchor(Vector3 World, Vector2 Screen);
internal sealed record ShotSubject(string Path, string AssetSha256, string? Spawn, (string Sheet, uint Row)[] Ids, EffectDimensions? Size = null);
internal sealed record ShotPlace(string GameBuild, uint Territory, uint Map, string Recorder, string? Studio, string? Editor);

internal sealed class ShotLog(ShotSubject subject, ShotPlace place)
{
    internal const string Schema = "vfx-shot-raw/1", Suffix = ".shot.json";
    private const int MaxSamples = 4000;
    private static readonly JsonSerializerOptions Json = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    private readonly object sync = new();
    private readonly List<string> samples = [];
    private string? last;
    private bool closed;
    private Vector2 viewport;
    private ShotAnchor[] anchors = [];

    internal bool HasAnchors { get { lock (sync) return anchors.Length > 0; } }
    internal int Count { get { lock (sync) return samples.Count; } }

    // Points the game itself put on the screen, to check the camera data against.
    internal void SetAnchors(Vector2 size, ShotAnchor[] points)
    {
        lock (sync) if (!closed) (viewport, anchors) = (size, points);
    }

    // `qpc` is the clock of the recorded frames. A state equal to the last one adds nothing.
    internal void Add(long qpc, ShotCamera camera, ShotActor player, ShotActor? end, ShotEffect? effect)
    {
        string state = JsonSerializer.Serialize(new
        {
            camera = new
            {
                position = V(camera.Position), lookAt = V(camera.LookAt), viewProjection = camera.ViewProjection.Select(N), view = camera.View.Select(N), projection = camera.Projection.Select(N),
                fov = N(camera.FoV), aspect = N(camera.Aspect), near = N(camera.Near), distance = N(camera.Distance), dirH = N(camera.DirH), dirV = N(camera.DirV),
            },
            player = Actor(player), end = end == null ? null : Actor(end),
            effect = effect == null ? null : new
            {
                position = V(effect.Position), scale = V(effect.Scale),
                rotation = new[] { N(effect.Rotation.X), N(effect.Rotation.Y), N(effect.Rotation.Z), N(effect.Rotation.W) },
            },
        }, Json);
        lock (sync)
        {
            if (closed || state == last || samples.Count >= MaxSamples) return;
            last = state;
            samples.Add("{\"qpc\":" + qpc.ToString(System.Globalization.CultureInfo.InvariantCulture) + "," + state[1..]);
        }
    }

    // Ends the log: the take is over and the export is about to read it.
    internal void Write(string index, string requestToken)
    {
        string head, body;
        lock (sync)
        {
            closed = true;
            if (samples.Count == 0) throw new InvalidOperationException("录制期间没有读到镜头。");
            head = JsonSerializer.Serialize(new
            {
                schema = Schema, requestToken,
                effect = new { path = subject.Path, sha256 = subject.AssetSha256, spawn = subject.Spawn, size = subject.Size?.Size, width = subject.Size?.Width, ids = subject.Ids.Select(i => new { sheet = i.Sheet, row = i.Row }) },
                place = new { gameBuild = place.GameBuild, territory = place.Territory, map = place.Map, recorder = place.Recorder, studio = place.Studio, editor = place.Editor },
                viewport = new[] { N(viewport.X), N(viewport.Y) },
                anchors = anchors.Select(a => new { world = V(a.World), screen = new[] { N(a.Screen.X), N(a.Screen.Y) } }),
            }, Json);
            body = string.Join(",\n", samples);
        }
        string target = index + Suffix, temp = target + ".tmp";
        File.WriteAllText(temp, head[..^1] + ",\"samples\":[\n" + body + "\n]}\n", new UTF8Encoding(false));
        File.Move(temp, target, true);
    }

    private static object Actor(ShotActor a) => new { kind = a.Kind, position = V(a.Position), rotation = N(a.Rotation), radius = N(a.Radius) };
    private static double?[] V(Vector3 v) => [N(v.X), N(v.Y), N(v.Z)];
    // JSON has no infinity; a reversed depth projection has one.
    private static double? N(float? v) => v is { } x && float.IsFinite(x) ? x : null;
    private static double? N(float v) => float.IsFinite(v) ? v : null;
}
