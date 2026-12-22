"""M1: the record of a shot against a pinhole camera worked out separately."""
import json
import math
from pathlib import Path
import sys
import unittest

import numpy as np

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
sys.path.insert(0, str(Path(__file__).resolve().parent))
import export_fan_ae as tool  # noqa: E402
import shot_record  # noqa: E402
import test_s9  # noqa: E402

FOV = 0.78


class Pinhole:
    """Picture position by similar triangles: no matrix, so nothing shared with the code under test."""

    def __init__(self, position, target, width, height, up=(0, 1, 0)):
        self.position, self.size = np.array(position, float), (width, height)
        self.forward = np.array(target, float) - self.position
        self.forward /= np.linalg.norm(self.forward)
        self.right = np.cross(self.forward, up)
        self.right /= np.linalg.norm(self.right)
        self.up = np.cross(self.right, self.forward)
        self.focal = height / 2 / math.tan(FOV / 2)

    def pixel(self, point):
        d = np.array(point, float) - self.position
        depth = d @ self.forward
        return np.array([self.size[0] / 2 + self.focal * (d @ self.right) / depth, self.size[1] / 2 - self.focal * (d @ self.up) / depth])

    def matrix(self, shift=(0, 0)):
        """The game's kind of matrix: row vectors, reversed depth, no far plane."""
        view = np.eye(4)
        view[:3, 0], view[:3, 1], view[:3, 2] = self.right, self.up, -self.forward
        view[3, :3] = [-self.position @ self.right, -self.position @ self.up, self.position @ self.forward]
        y = 1 / math.tan(FOV / 2)
        projection = np.array([[y * self.size[1] / self.size[0], 0, 0, 0], [0, y, 0, 0], [-2 * shift[0] / self.size[0], 2 * shift[1] / self.size[1], 0, -1], [0, 0, 0.1, 0]])
        return view @ projection


class MathTests(unittest.TestCase):
    shots = {"top": ((100, 20, 50), (100, 0, 50), (0, 0, -1)), "45": ((100, 14, 64), (100, 0, 50), (0, 1, 0)), "side": ((87, 6, 41), (101, 1, 52), (0, 1, 0))}

    def camera(self, name, size=(2560, 1440)):
        position, target, up = self.shots[name]
        real = Pinhole(position, target, *size, up=up)
        return real, shot_record.Camera({"camera": {"viewProjection": real.matrix().ravel().tolist()}}, *size)

    def test_points_land_where_a_pinhole_puts_them(self):
        for name in self.shots:
            real, camera = self.camera(name)
            for point in ((100, 0, 50), (103, 0, 48), (98, 2, 52), (101, -1, 47)):
                found, weight = camera.pixels([point])
                np.testing.assert_allclose(found[0], real.pixel(point), atol=1e-6, err_msg=f"{name} {point}")
                self.assertGreater(weight[0], 0)
            np.testing.assert_allclose(camera.center(), real.position, atol=1e-6)
            np.testing.assert_allclose(camera.forward(), real.forward, atol=1e-9)

    def test_picture_and_ground_convert_both_ways(self):
        origin = (100, 0.5, 50)
        for name in self.shots:
            real, camera = self.camera(name)
            to_pixel = camera.ground(origin)
            for x, z in ((0, 0), (3.5, -2), (-4, 1.25)):
                pixel = shot_record._apply(to_pixel, (x, z))
                np.testing.assert_allclose(pixel, real.pixel((origin[0] + x, origin[1], origin[2] + z)), atol=1e-6)
                np.testing.assert_allclose(shot_record._apply(np.linalg.inv(to_pixel), pixel), (x, z), atol=1e-6)


class ExportTests(unittest.TestCase):
    width, height = 32, 18
    _base = test_s9.LibraryTests
    setUp, generic, label = _base.setUp, _base.generic, _base.label
    write_index, edge_tile, write_frame, decode, make_paced = (
        _base.write_index, _base.edge_tile, _base.write_frame, _base.decode, _base.make_paced)

    def sample(self, qpc, real, player=(100, 0, 50), shift=(0, 0), **more):
        flat = real.matrix(shift).ravel().tolist()
        actor = lambda kind, p: {"kind": kind, "position": list(p), "rotation": 0.0, "radius": 0.5}
        end = more.get("end")
        effect = more.get("effect")
        return {"qpc": qpc, "camera": {"position": real.position.tolist(), "lookAt": [0, 0, 0], "viewProjection": flat, "view": flat, "projection": flat,
                                       "fov": FOV, "aspect": 16 / 9, "near": 0.1, "distance": 20, "dirH": 0, "dirV": -1.5},
                "player": actor("player", player), "end": end and actor("standin", end),
                "effect": effect and {"position": list(effect), "rotation": [0, 0, 0, 1], "scale": list(more.get("scale", (1, 1, 1)))}}

    def export(self, samples, spawn="ground", anchors=None, token="fixture-07", real=None, **asked):
        self.generic()
        self.label()
        real = real or self.top
        # The window is twice as large as the recorded picture.
        points = anchors if anchors is not None else [{"world": list(p), "screen": (real.pixel(p) * 2).tolist()} for p in ((100, 0, 50), (103, 0, 52), (98, 2, 49))]
        shot_record.raw_path(self.index).write_text(json.dumps({
            "schema": shot_record.RAW_SCHEMA, "requestToken": token, "viewport": [64, 36], "anchors": points, "samples": samples,
            "effect": {"path": "vfx/omen/eff/a.avfx", "sha256": "ab", "spawn": spawn, "ids": [{"sheet": "Omen", "row": 120}], **asked},
            "place": {"gameBuild": "2026.12.01", "territory": 448}}), encoding="utf-8")
        self.out = self.root / "素材库" / "组" / test_s9.NAME
        report = tool.export_paced(self.index, self.out, formats=["exr"])
        path = self.out / shot_record.FILE
        return report, json.loads(path.read_text(encoding="utf-8")) if path.exists() else None

    @property
    def top(self):
        return Pinhole((100, 20, 50), (100, 0, 50), 32, 18, up=(0, 0, -1))

    def test_a_vertical_shot_in_metres(self):
        report, shot = self.export([self.sample(0, self.top, effect=(101, 0, 50))])
        high = 2 * 20 * math.tan(FOV / 2)
        ground, camera = shot["ground"], shot["camera"]
        self.assertAlmostEqual(ground["heightMetres"], high, places=5)
        self.assertAlmostEqual(ground["widthMetres"], high * 16 / 9, places=5)
        self.assertTrue(ground["uniformScale"] and camera["fixed"] and shot["check"]["reliable"])
        self.assertAlmostEqual(ground["atOrigin"]["metresPerPixel"][0], high / 18, places=6)
        self.assertAlmostEqual(camera["heightAboveGround"], 20, places=5)
        self.assertAlmostEqual(camera["pitchDownDegrees"], 90, places=4)
        self.assertEqual((shot["effect"]["origin"], shot["effect"]["originFrom"], shot["effect"]["ids"][0]["row"]), ([101, 0, 50], "effect", 120))
        self.assertEqual(report["shot"]["summary"], f"俯视（90.0°） · 镜头离地 20.0 米 · 画面覆盖 {high * 16 / 9:.1f} × {high:.1f} 米 · 范围半径 1 米")
        row = tool.scan_exports(self.root)["exports"][0]
        self.assertEqual(row["shot"], report["shot"]["summary"])
        # East is right and north is up in this shot.
        corners = np.array(ground["cornersMetres"])
        self.assertTrue(corners[0][0] < corners[1][0] and corners[0][1] < corners[3][1])
        self.assertEqual(shot["time"]["firstVisibleFrame"], 1)

    def test_the_size_it_was_played_at(self):
        _, shot = self.export([self.sample(0, self.top, effect=(100, 0, 50), scale=(5, 1, 5))])
        self.assertEqual((shot["effect"]["playedSize"], shot["effect"]["radiusMetres"]), (5, 5))
        self.assertIn("范围半径 5 米", shot["summary"])
        self.assertEqual((shot["effect"]["playedHeight"], shot["picture"]), (1, {"width": 32, "height": 18}))
        self.tearDownExport()
        _, shot = self.export([self.sample(0, self.top)])
        self.assertIsNone(shot["effect"]["playedSize"])
        self.assertNotIn("范围半径", shot["summary"])

    def test_the_state_of_an_effect_on_a_character_is_not_used(self):
        _, shot = self.export([self.sample(0, self.top, effect=(1e30, 0, 5), scale=(7e8, 1e-30, 3))], spawn="self")
        effect = shot["effect"]
        self.assertEqual((effect["object"], effect["playedSize"], effect["radiusMetres"], effect["originFrom"]), (None, None, None, "player"))
        self.assertNotIn("范围", shot["summary"])

    def test_a_line_has_a_length_and_a_width(self):
        _, shot = self.export([self.sample(0, self.top, effect=(100, 0, 50), scale=(2.5, 1, 80))], size=40, width=10)
        effect = shot["effect"]
        self.assertEqual((effect["lengthMetres"], effect["widthMetres"], effect["radiusMetres"], effect["playedSize"]), (80, 5, None, None))
        self.assertIn("范围长 80 × 宽 5 米", shot["summary"])
        self.assertNotIn("半径", shot["summary"])
        self.assertEqual(shot["picture"], {"width": 32, "height": 18})
        self.tearDownExport()
        _, shot = self.export([self.sample(0, self.top)], size=40, width=10)      # the effect itself was not seen
        self.assertEqual((shot["effect"]["lengthMetres"], shot["effect"]["widthMetres"]), (40, 10))

    def test_the_size_of_the_picture_does_not_change_the_metres(self):
        _, small = self.export([self.sample(0, self.top)])
        self.assertAlmostEqual(small["ground"]["widthMetres"], 2 * 20 * math.tan(FOV / 2) * 16 / 9, places=5)
        large = shot_record.Camera({"camera": {"viewProjection": Pinhole((100, 20, 50), (100, 0, 50), 2560, 1440, up=(0, 0, -1)).matrix().ravel()}}, 2560, 1440)
        back = np.linalg.inv(large.ground((100, 0, 50)))
        self.assertAlmostEqual(float(np.linalg.norm(shot_record._apply(back, (2560, 720)) - shot_record._apply(back, (0, 720)))), small["ground"]["widthMetres"], places=5)

    def test_a_tether(self):
        _, shot = self.export([self.sample(0, self.top, end=(103, 1, 54))], spawn="link")
        link = shot["link"]
        self.assertAlmostEqual(link["horizontalDistance"], 5, places=6)
        self.assertAlmostEqual(link["distance"], math.sqrt(26), places=6)
        self.assertAlmostEqual(link["edgeToEdge"], 4, places=6)
        self.assertIn("连线 5.1 米", shot["summary"])

    def test_a_slanted_shot_has_no_single_scale(self):
        real = Pinhole((100, 14, 64), (100, 0, 50), 32, 18)
        _, shot = self.export([self.sample(0, real)], real=real)
        self.assertFalse(shot["ground"]["uniformScale"])
        self.assertAlmostEqual(shot["camera"]["pitchDownDegrees"], 45, places=4)
        self.assertIsNotNone(shot["ground"]["cornersMetres"])
        flat = Pinhole((100, 2, 64), (100, 1.5, 50), 32, 18)
        self.tearDownExport()
        _, shot = self.export([self.sample(0, flat)], real=flat)
        self.assertIsNone(shot["ground"]["cornersMetres"])
        self.assertTrue(any("地平线" in n for n in shot["notes"]))

    def tearDownExport(self):
        import shutil
        shutil.rmtree(self.root / "素材库")

    def test_a_camera_that_moves_is_reported(self):
        other = Pinhole((102, 20, 50), (102, 0, 50), 32, 18, up=(0, 0, -1))
        _, shot = self.export([self.sample(0, self.top), self.sample(14500, other)])
        self.assertFalse(shot["camera"]["fixed"])
        self.assertIn("镜头动过", shot["summary"])

    def test_anti_aliasing_is_not_a_moving_camera(self):
        # The shift is real: the game's own answer includes it. The same camera without it is what is kept.
        shifts = [(0.4, -0.3), (-0.45, 0.2), (0.1, 0.45), (-0.2, -0.45)]
        moved = [{"world": list(p), "screen": ((self.top.pixel(p) + shifts[0]) * 2).tolist()} for p in ((100, 0, 50), (103, 0, 52))]
        _, shot = self.export([self.sample(q, self.top, shift=s) for q, s in zip((0, 11500, 13500, 15500), shifts)], anchors=moved)
        self.assertTrue(shot["camera"]["fixed"] and shot["check"]["reliable"], shot["notes"])
        self.assertLess(shot["camera"]["movedPixels"], 1e-6)
        self.assertLess(shot["check"]["maxErrorPixels"], 1e-6)
        np.testing.assert_allclose(shot["ground"]["atOrigin"]["pixel"], self.top.pixel((100, 0, 50)), atol=1e-5)

    def test_disagreeing_with_the_game_is_said(self):
        _, shot = self.export([self.sample(0, self.top)], anchors=[{"world": [100, 0, 50], "screen": [40, 18]}])
        self.assertFalse(shot["check"]["reliable"])
        self.assertIn("米数不可靠", shot["summary"])
        self.tearDownExport()
        _, shot = self.export([self.sample(0, self.top)], anchors=[])
        self.assertFalse(shot["check"]["reliable"])

    def test_nothing_about_the_shot_stops_the_export(self):
        report, shot = self.export([self.sample(0, self.top)], token="another take")
        self.assertTrue(shot is None and "shot" not in report and "shotSkipped" not in report)
        self.tearDownExport()
        broken = self.sample(0, self.top)
        broken["camera"]["viewProjection"] = [None] * 16
        report, shot = self.export([broken])
        self.assertIsNone(shot)
        self.assertIn("未生成拍摄记录", report["shotSkipped"])
        self.assertEqual(tool.verify_export(self.out)["formatStates"]["exr"]["state"], "verified")
        self.tearDownExport()
        report, shot = self.export([{"qpc": 0}])
        self.assertIn("shotSkipped", report)

    def test_a_reexport_keeps_it(self):
        _, shot = self.export([self.sample(0, self.top)])
        tool.add_formats(self.index, self.out, ["exr"], overwrite=True)
        self.assertEqual(json.loads((self.out / shot_record.FILE).read_text(encoding="utf-8")), shot)
        self.assertIn("shot", json.loads((self.out / "sequence.json").read_bytes()))


if __name__ == "__main__":
    unittest.main()
