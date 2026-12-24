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
        // R3k: tried 100 m up, recorded with the character on the floor.
        {
            var up = new Vector3(3, 100, -7);
            var eye = up + new Vector3(0.7f, 92, 5);
            var view = View(eye, 0.3f, -1.559f, 0.27f, up, 0.7f);
            var place = player with { Y = player.Y + view.Lift(player.Y) };
            Require(view.Ground == 100 && place == up && Vector3.Distance(view.Position(place, 0.7f), eye) < 1e-3f, "应回到试播时的高度。");
            // R9e: the whole place is kept, and moving sideways with the same view is something new to keep.
            Require(view.Place is [3, 100, -7] && Math.Abs(view.Facing!.Value - 0.7f) < 1e-6f && !view.SameAs(view with { Place = [9, 100, -7] }) &&
                !view.SameAs(view with { Facing = 0.9f }) && !view.SameAs(view with { Place = null }) && (view with { Place = null, Facing = null }).Valid &&
                !(view with { Place = [1, 2] }).Valid && !(view with { Place = [1, float.NaN, 2] }).Valid, "完整坐标没有正确记下。");
            // R9d: what hangs on the character takes the character along; what lies in the scene does not.
            var height = new BatchHeight(20);
            Require(height.For(view, true) == (20, 80) && height.For(view, false) == (100, 0) && height.For(null, false) == (20, 0) &&
                height.For(view with { Ground = null }, false) == (20, 0), "特效和角色的高度分配错误。");
            Require(!height.Away(20), "没有调过不应放回。");
            height.Put(100);
            Require(height.Away(100) && !height.Away(50) && height.For(null, false) == (20, 0), "只应放回自己调过的高度。");
            height.Continue(100);
            Require(height.Home == 20 && height.Away(100), "只在水平方向挪动时，仍应放回开始时的高度。");
            height.Continue(50);
            Require(height.Home == 50 && !height.Away(50) && height.For(view, false) == (100, 0), "用户改了高度后，应以现在的为准。");
            Require(view.Lift(100.01f) == 0 && view.Lift(150) == -50 && (view with { Ground = null }).Lift(0) == 0, "高度相同或没有记过时不应移动。");
            Require(!view.SameAs(view with { Ground = 0 }) && view.SameAs(view with { Taken = default }) && (view with { Ground = null }).Valid && !(view with { Ground = float.NaN }).Valid, "高度变了应重新记。");
        }
        // The first batch in the game: 297.2 m up at 11.73 degrees showed 61.1 m.
        var far = View(player + new Vector3(0, 297.2466f, 0), 0, -1.559f, 0.204808518f, player, 0);
        Require(Math.Abs(far.MetresHigh - 61.1) < 0.1 && far.Coverage.StartsWith("108.6×61.1") && Math.Abs(far.PixelsPerMetre - 23.6) < 0.1, "画面大小换算错误：" + far.Coverage);

        // A view kept while the picture was still zooming is judged by its numbers.
        {
            var eye = player + new Vector3(0, 100, 0);
            var view = View(eye, 0.3f, -1.559f, 0.2f, player, 0.7f);
            var zooming = view with { Points = View(eye, 0.3f, -1.559f, 0.3f, player, 0.7f).Points };
            Require(zooming.Error(player, 0.7f, 2560, 1440, p => Project(p, eye, 0.3f, -1.559f, 0.2f, 2560, 1440)) < 0.5f, "焦距没变完时记的点不应影响核对。");
        }

        // The game as its log showed it: a written heading is pulled back by up to pi/40 towards the one before, and
        // the angle of view glides. Nothing moves the camera, or a key does for a while (R3f).
        foreach (float from in new[] { 1.2f, 1.60f, 1.52f, 1.5013f, 1.4227f, -2.9f, 1.49596f, 1.50674f, 1.5005f, 1.5022f })
        foreach (float zoom in new[] { 0.78f, 0.1173f, 0.1641f })
        foreach (long held in new[] { 0L, 60, 2500 })
        {
            var eye = player + new Vector3(-0.701f, 271.607f, -15.303f);
            const float Wanted = 1.50135f;
            var view = View(eye, Wanted, -1.559f, 0.1641f, player, 0);
            var aim = new CameraAim(view.Pose(player, 0), true, 0);
            float heading = from, fov = zoom;
            var at = view.Position(player, 0);
            void Write()
            {
                at = aim.Command.Position;
                if (aim.PlaceOnly) return;
                heading = aim.Command.DirH - Math.Clamp(CameraView.Wrap(aim.Command.DirH - heading), -MathF.PI / 40, MathF.PI / 40);
            }
            Write();
            var result = CameraAim.Result.Wait;
            float? off = null;
            long now = 0;
            for (; now < 15_000 && result is (CameraAim.Result.Wait or CameraAim.Result.Write); now += 8)
            {
                fov += (aim.Command.FoV - fov) * (1 - MathF.Exp(-0.008f * 4.27f));
                var drawn = aim.Command with { DirH = heading, FoV = fov, Position = at + new Vector3(0, 0.06f, 0) };
                if (now < held) at.Y += 20 * 0.008f;
                off = view.Error(player, 0, 2560, 1440, p => Project(p, drawn.Position, drawn.DirH, drawn.DirV, drawn.FoV, 2560, 1440));
                result = aim.Look(off, drawn, now);
                if (result == CameraAim.Result.Write) Write();
            }
            Require(result == CameraAim.Result.Done && off < 1 && Math.Abs(fov / 0.1641f - 1) <= CameraAim.ZoomTolerance && now < 4000 + held && Math.Abs(at.Y - aim.Command.Position.Y) < 1e-3f && aim.Command.FoV == view.FoV,
                $"应能摆准（原来 {from}、{zoom}、按住 {held} 毫秒）：{result}，差 {off}，焦距 {fov}，{now} 毫秒，写了 {aim.Written} 次。");
        }
        // R9c: far from the middle of the map only some headings exist, and the character may stand elsewhere than when the effect was tried.
        foreach (var stand in new[] { new Vector3(0, 0, 0), new(0, 0, -41), new(3, 0, 75), new(100, 0, -88.7f), new(-120, 5, 0.4f) })
        foreach (float turned in new[] { 0f, 0.7f, -1.57f })
        foreach (float from in new[] { -0.0862f, -0.0755f, -0.0216f, -0.0054f, -0.0021f, 0, 0.0054f, 0.0108f, 0.0431f, 0.0785f, 2 })
        {
            var view = View(new(0.3f, 32, -0.9f), 1.54924f, -1.559f, 0.78f, new(0, 0, 0), 0);
            var wanted = view.Pose(stand, turned);
            float reach = 0.06f * MathF.Cos(wanted.DirV);
            // The heading as the game works it out again from where the camera and its place are.
            float Kept(float h) => MathF.Atan2(wanted.Position.X + reach * MathF.Sin(h) - wanted.Position.X, wanted.Position.Z + reach * MathF.Cos(h) - wanted.Position.Z);
            float most = Math.Max(Math.Abs(wanted.Position.X), Math.Abs(wanted.Position.Z)), apart = (MathF.BitIncrement(most) - most) / reach;
            var aim = new CameraAim(wanted, true, 0);
            float heading = Kept(wanted.DirH + from);
            void Write()
            {
                if (!aim.PlaceOnly) heading = Kept(aim.Command.DirH - Math.Clamp(CameraView.Wrap(aim.Command.DirH - heading), -MathF.PI / 40, MathF.PI / 40));
            }
            Write();
            var result = CameraAim.Result.Wait;
            float off = 0;
            for (long now = 0; now < 15_000 && result is (CameraAim.Result.Wait or CameraAim.Result.Write); now += 8)
            {
                var drawn = wanted with { DirH = heading, Position = wanted.Position + new Vector3(0, 0.06f, 0) };
                result = aim.Look(view.Error(stand, turned, 2560, 1440, p => Project(p, drawn.Position, drawn.DirH, drawn.DirV, drawn.FoV, 2560, 1440)), drawn, now);
                if (result == CameraAim.Result.Write) Write();
            }
            off = Math.Abs(CameraView.Wrap(heading - wanted.DirH));
            Require(result == CameraAim.Result.Done && aim.Written <= 4 && off <= Math.Max(CameraAim.AngleTolerance, 0.61f * apart),
                $"换了站位也应摆到最近的朝向（{stand}、{turned}、差 {from}）：{result}，差 {off}，写了 {aim.Written} 次。");
        }
        // Nothing helps, it keeps moving, or it cannot be read: never taken for good.
        var stuck = new CameraAim(new(default, 0, -1.5f, 0.4f), true, 0);
        var last = CameraAim.Result.Wait;
        for (long now = 0; now < 12_000 && last != CameraAim.Result.Failed; now += 16) last = stuck.Look(43.7f, new CameraPose(default, 1, -1.5f, 0.4f), now);
        Require(last == CameraAim.Result.Failed && stuck.Written == CameraAim.Tries, "修不好应失败。");
        // A key that stays down: never taken for a fault of the effect, and not written against.
        foreach (float speed in new[] { 20f, -20, 0.1f })
        {
            var wanted = new CameraPose(new(0, 154, 0), 0, -1.5f, 0.4f);
            var pushed = new CameraAim(wanted, true, 0);
            var at = wanted.Position;
            last = CameraAim.Result.Wait;
            for (long now = 0; now < 12_000 && last is CameraAim.Result.Wait or CameraAim.Result.Write; now += 8)
            {
                last = pushed.Look(0.2f, wanted with { Position = at }, now);
                if (last == CameraAim.Result.Write) at = pushed.Command.Position;
                at.Y += speed * 0.008f;
            }
            // So slow that it stays in place while it is looked at: the recording itself watches the place.
            Require(speed == 0.1f ? last == CameraAim.Result.Done : last == CameraAim.Result.Moving && pushed.Written == 1 && pushed.Rise > 0 == speed > 0, $"镜头自己在动时应说明，不算特效失败：{speed}，{last}。");
        }
        foreach (var drawn in new CameraPose?[] { null, new(default, 0, -1.5f, 0.41f) })
        {
            var never = new CameraAim(new(default, 0, -1.5f, 0.4f), true, 0);
            for (long now = 0; now <= CameraAim.LimitMs; now += 100) Require(never.Look(1, drawn, now) == CameraAim.Result.Wait, "还没到位时应等。");
            Require(never.Look(1, drawn, CameraAim.LimitMs + 1) == CameraAim.Result.Failed, "一直不到位应失败。");
        }
        var moving = new CameraAim(new(default, 0, -1.5f, 0.4f), true, 0);
        for (long now = 0; now < 2400; now += 100) Require(moving.Look(now % 300 == 0 ? 5 : 1, new(default, 0, -1.5f, 0.4f), now) != CameraAim.Result.Done, "还在动时不应算摆好。");
        // A frame of an earlier take: the numbers of the game and its view matrix.
        foreach (var (h, v) in new[] { (1.4659f, -1.559f), (-2.6f, -0.8f), (0.3f, 0.4f) })
        {
            var (sh, ch) = MathF.SinCos(h);
            var (sv, cv) = MathF.SinCos(v);
            float[] matrix = [ch, sh * sv, sh * cv, 0, 0, cv, -sv, 0, -sh, ch * sv, ch * cv, 0, 0, 0, 0, 1];
            var drawn = CameraPose.Drawn(default, matrix, 0.4f);
            Require(Math.Abs(drawn.DirH - h) < 1e-4f && Math.Abs(drawn.DirV - v) < 1e-4f, "镜头方向换算错误。");
        }

        CameraView At(float height, bool free = true) => View(player + new Vector3(0, height, 0), 0, -1.559f, 0.4f, player, 0, free: free);
        Require(CameraLimits.When(false, false) == CameraLimits.Return.Now && CameraLimits.When(true, true) == CameraLimits.Return.Now &&
            CameraLimits.When(true, false) == CameraLimits.Return.Never && CameraLimits.When(false, true) == CameraLimits.Return.Later &&
            CameraLimits.When(false, null) == CameraLimits.Return.Later && CameraLimits.When(true, null) == CameraLimits.Return.Later,
            "批量中途开关自由镜头后，焦距范围应还给它所属的镜头。");
        var track = new PreviewTracker();
        Require(track.Observe(1, "a", At(60), 0) == null && track.Observe(1, "a", At(60), 400) == null, "镜头没停稳不应保存。");
        Require(track.Observe(1, "a", At(60), 500) is { Path: "a" } s && s.View.SameAs(At(60)), "停稳后应保存。");
        Require(track.Observe(1, "a", At(60), 5000) == null, "没有变化不应重复保存。");
        Require(track.Observe(1, "a", At(70), 5100) == null && track.Observe(1, "a", At(80), 5200) == null && track.Observe(1, "a", At(80), 5700)!.Value.View.SameAs(At(80)), "再次调整后应以最新的为准。");
        var late = At(85) with { Points = At(95).Points };
        track.Observe(1, "a", late, 5710);
        Require(track.Observe(1, "a", At(85), 6300)!.Value.View.Points[1][3] == At(85).Points[1][3], "应记停稳后的画面。");
        // The end of a playback keeps its last view, even a moving one.
        track.Observe(1, "a", At(90), 6400);
        Require(track.Observe(1, null, null, 6500)!.Value.View.SameAs(At(90)), "播放结束时应留下最后的镜头。");
        Require(track.Observe(1, null, null, 6600) == null, "结束后不应再保存。");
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
        Require(store.Of("b.avfx")!.Place is { Length: 3 } && store.Of("b.avfx")!.Facing != null, "完整坐标应能存取。");
        Require(store.Of("a.avfx") == null && store.Of("b.avfx") is { } kept && kept.SameAs(At(75)) && kept.Ground == 0 && kept.Points.Length == 5 && !File.Exists(file + ".tmp"), "重新读取后应一致。");
        // Views from before R3k have no height.
        var older = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(file))!;
        older["cameras"]!["b.avfx"]!.AsObject().Remove("ground");
        File.WriteAllText(file, older.ToJsonString());
        store = new PreviewCameras(folder);
        Require(store.Of("b.avfx") is { Ground: null }, "旧的机位记录应能读取。");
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
