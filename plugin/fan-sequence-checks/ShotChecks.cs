using System.Numerics;
using System.Text.Json;
using VfxRecorder;

internal static class ShotChecks
{
    internal static void Run(string directory)
    {
        var shot = new ShotLog(new("vfx/omen/eff/a.avfx", "ab", "ground", [("Omen", 120)]), new("2026.12.01", 448, 5, "0.8.0", null, "1.9.4.6"));
        string index = Path.Combine(directory, "draws-9-9.json");
        try { shot.Write(index, "t"); throw new Exception("没有读到镜头时不应写出记录。"); } catch (InvalidOperationException) { }
        shot = new ShotLog(new("vfx/omen/eff/a.avfx", "ab", "ground", [("Omen", 120)], new EffectDimensions(80, 5, 1)), new("2026.12.01", 448, 5, "0.8.0", null, "1.9.4.6"));
        float[] matrix = [1, 0, 0, 0, 0, 1, 0, 0, 0, 0, float.PositiveInfinity, 0, 0, 0, 0, 1];
        ShotCamera Camera(float height) => new(new(0, height, 0), default, matrix, matrix, matrix, 0.78f, 16f / 9, 0.1f, 20, 0, null);
        var player = new ShotActor("player", new(1, 2, 3), 0.5f, 0.5f);
        shot.SetAnchors(new(2560, 1440), [new(new(1, 2, 3), new(100, 200))]);
        shot.Add(10, Camera(20), player, null, null);
        shot.Add(11, Camera(20), player, null, null);
        Require(shot.Count == 1, "没有变化的画面不应重复记录。");
        shot.Add(12, Camera(21), player, player with { Kind = "standin" }, new(new(4, 5, 6), Quaternion.Identity, Vector3.One));
        Parallel.For(0, 200, i => shot.Add(100 + i, Camera(30 + i), player, null, null));
        shot.Write(index, "token");
        int kept = shot.Count;
        shot.Add(999, Camera(999), player, null, null);
        Require(shot.Count == kept && !File.Exists(index + ".shot.json.tmp"), "写出之后不应再改动。");
        using var saved = JsonDocument.Parse(File.ReadAllBytes(index + ".shot.json"));
        var r = saved.RootElement;
        var samples = r.GetProperty("samples");
        Require(r.GetProperty("schema").GetString() == "vfx-shot-raw/1" && r.GetProperty("requestToken").GetString() == "token" &&
            r.GetProperty("effect").GetProperty("ids")[0].GetProperty("row").GetInt32() == 120 && r.GetProperty("anchors").GetArrayLength() == 1 &&
            r.GetProperty("effect").GetProperty("size").GetDouble() == 80 && r.GetProperty("effect").GetProperty("width").GetDouble() == 5, "拍摄参数的开头错误。");
        Require(samples.GetArrayLength() == 202 && samples[0].GetProperty("qpc").GetInt64() == 10 &&
            samples[0].GetProperty("camera").GetProperty("projection")[10].ValueKind == JsonValueKind.Null &&
            samples[1].GetProperty("end").GetProperty("kind").GetString() == "standin" &&
            samples[1].GetProperty("effect").GetProperty("position")[1].GetDouble() == 5, "拍摄参数的内容错误。");
        Console.WriteLine("Shot checks passed.");
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
    }
}
