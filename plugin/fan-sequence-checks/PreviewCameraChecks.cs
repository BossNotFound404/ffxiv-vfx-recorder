using System.Numerics;
using VfxRecorder;

internal static class PreviewCameraChecks
{
    // A pinhole camera with the game's angles: looks along -(sin H cos V, -sin V, cos H cos V).
    private static Vector2? Project(Vector3 point, Vector3 eye, float h, float v, float fov, int width, int height)
    {
        var forward = new Vector3(-MathF.Sin(h) * MathF.Cos(v), MathF.Sin(v), -MathF.Cos(h) * MathF.Cos(v));
        var right = Vector3.Normalize(new Vector3(MathF.Cos(h), 0, -MathF.Sin(h)));
        var up = Vector3.Cross(right, forward);
        var d = point - eye;
        float depth = Vector3.Dot(d, forward), scale = height / 2f / MathF.Tan(fov / 2);
        return depth <= 0 ? null : new(width / 2f + Vector3.Dot(d, right) / depth * scale, height / 2f - Vector3.Dot(d, up) / depth * scale);
    }

    private static CameraView View(Vector3 eye, float h, float v, float fov, Vector3 player, float facing, int width = 2560, int height = 1440, bool free = true)
    {
        var points = new[] { new Vector3(0, 1, 0), new(2, 1, 0), new(-2, 1, 0), new(0, 3, 0), new(0, 1, 2) }
            .Select(o => (player + o, Project(player + o, eye, h, v, fov, width, height)!.Value));
        return CameraView.Take(free, eye, h, v, fov, 0.06f, Vector3.Distance(eye, player), player, facing, width, height, points, new DateTime(2026, 12, 23));
    }

    internal static void Run(string directory)
    {
        var player = new Vector3(3, 0, -7);
        foreach (float v in new[] { -1.559f, -0.6f })
        {
            var eye = player + new Vector3(MathF.Sin(0.4f) * MathF.Cos(v), -MathF.Sin(v), MathF.Cos(0.4f) * MathF.Cos(v)) * 60;
            var view = View(eye, 0.4f, v, 0.4f, player, 1.2f);
            Require(view.Valid, "正常的机位应有效。");
            // Put back at another place, facing elsewhere, at another resolution.
            foreach (var (place, facing, width, height) in new[] { (player, 1.2f, 2560, 1440), (new Vector3(-90, 12, 44), -2.9f, 2560, 1440), (player, 3.1f, 1920, 1080), (player, 0f, 1280, 1024) })
            {
                float h = view.Heading(facing);
                var at = view.Position(place, facing);
                float? off = view.Error(place, facing, width, height, p => Project(p, at, h, v, view.FoV, width, height));
                Require(off < 0.5f, $"还原后的画面应和记录一致，差 {off} 像素（{facing}，{width}×{height}）。");
                off = view.Error(place, facing, width, height, p => Project(p, at + new Vector3(1, 0, 0), h, v, view.FoV, width, height));
                Require(off > CameraView.PixelTolerance, "镜头偏 1 米应能发现。");
                off = view.Error(place, facing, width, height, p => Project(p, at, h, v, view.FoV * 1.05f, width, height));
                Require(off > CameraView.PixelTolerance, "焦距不对应能发现。");
            }
            Require(view.Error(player, 1.2f, 2560, 1440, _ => null) == null, "看不到角色时不应当作对准。");
        }
        // The first batch in the game: 297.2 m up at 11.73 degrees showed 61.1 m.
        var far = View(player + new Vector3(0, 297.2466f, 0), 0, -1.559f, 0.204808518f, player, 0);
        Require(Math.Abs(far.MetresHigh - 61.1) < 0.1 && far.Coverage.StartsWith("108.6×61.1") && Math.Abs(far.PixelsPerMetre - 23.6) < 0.1, "画面大小换算错误：" + far.Coverage);

        CameraView At(float height, bool free = true) => View(player + new Vector3(0, height, 0), 0, -1.559f, 0.4f, player, 0, free: free);
        var track = new PreviewTracker();
        Require(track.Observe(1, "a", At(60), 0) == null && track.Observe(1, "a", At(60), 400) == null, "镜头没停稳不应保存。");
        Require(track.Observe(1, "a", At(60), 500) is { Path: "a" } s && s.View.SameAs(At(60)), "停稳后应保存。");
        Require(track.Observe(1, "a", At(60), 5000) == null, "没有变化不应重复保存。");
        Require(track.Observe(1, "a", At(70), 5100) == null && track.Observe(1, "a", At(80), 5200) == null && track.Observe(1, "a", At(80), 5700)!.Value.View.SameAs(At(80)), "再次调整后应以最新的为准。");
        // The end of a playback keeps its last view, even a moving one.
        track.Observe(1, "a", At(90), 5800);
        Require(track.Observe(1, null, null, 5900)!.Value.View.SameAs(At(90)), "播放结束时应留下最后的镜头。");
        Require(track.Observe(1, null, null, 6000) == null, "结束后不应再保存。");
        // Another effect: its own view, never the one before.
        track.Observe(2, "a", At(50), 7000);
        Require(track.Observe(3, "b", At(40), 7100) is { Path: "a" } before && before.View.SameAs(At(50)), "换特效时应先留下上一个的。");
        Require(track.Observe(3, "b", At(40), 7200) == null && track.Observe(3, "b", At(40), 7700) is { Path: "b" } b && b.View.SameAs(At(40)), "新的特效应记自己的机位。");
        // The free camera is closed while the effect still plays.
        track.Observe(3, "b", At(45), 8000);
        Require(track.Observe(3, "b", At(5, free: false), 8100)!.Value.View.SameAs(At(45)), "关掉自由镜头时应留下最后的自由镜头机位。");
        Require(track.Observe(3, "b", At(6, free: false), 9000) == null && track.Observe(3, null, null, 9100) == null, "关掉自由镜头后的普通镜头不应盖掉机位。");
        track.Observe(4, "b", At(6, free: false), 10_000);
        Require(track.Observe(4, "b", At(6, free: false), 10_500) is { } normal && !normal.View.Free, "重新播放后普通镜头也可以记。");
        // Unreadable for a while, and a batch.
        Require(track.Observe(4, "b", null, 11_000) == null, "读不到镜头时不应保存。");
        track.Observe(5, "c", At(33), 12_000);
        track.Reset();
        Require(track.Observe(5, null, null, 12_100) == null, "批量录制开始后不应再保存。");

        string folder = Path.Combine(directory, "cameras");
        Directory.CreateDirectory(folder);
        string file = Path.Combine(folder, PreviewCameras.FileName);
        var store = new PreviewCameras(folder);
        Require(!File.Exists(file) && store.Notice == null, "没有记录时不应建文件。");
        store.Set("a.avfx", At(60));
        store.Set("b.avfx", At(70));
        store.Set("b.avfx", At(75));
        store.Set("a.avfx", null);
        store = new PreviewCameras(folder);
        Require(store.Of("a.avfx") == null && store.Of("b.avfx") is { } kept && kept.SameAs(At(75)) && kept.Points.Length == 5 && !File.Exists(file + ".tmp"), "重新读取后应一致。");
        store.Set("bad.avfx", At(60) with { FoV = float.NaN });
        Require(store.Of("bad.avfx") == null, "不正常的数值不应保存。");
        File.WriteAllText(file, "{ broken");
        store = new PreviewCameras(folder);
        Require(store.Notice != null && !store.ReadOnly && Directory.GetFiles(folder, "*.broken-*").Length == 1, "读不出来的文件应另存。");
        store.Set("a.avfx", At(60));
        Require(new PreviewCameras(folder).Of("a.avfx") != null, "另存后应能继续记录。");
        File.WriteAllText(file, """{"version":99,"cameras":{}}""");
        store = new PreviewCameras(folder);
        store.Set("a.avfx", At(60));
        Require(store.ReadOnly && File.ReadAllText(file).Contains("99"), "更新版本的文件不应改动。");
        Console.WriteLine("Preview camera checks passed.");
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
    }
}
