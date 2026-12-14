"""Transparent stills (S7): the fit, resizing, and export from real index files."""
import json
from pathlib import Path
import subprocess
import sys
import unittest

import numpy as np
from PIL import Image

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
sys.path.insert(0, str(Path(__file__).resolve().parent))
import raw_pack  # noqa: E402
import still_export as still  # noqa: E402
import test_fan_operations  # noqa: E402  (imported as a module: its own tests are not rerun here)

FanOperationTests = test_fan_operations.FanOperationTests

TOOL = Path(still.__file__).with_name("export_fan_ae.py")


def layers(gain, emission, size=(4, 4)):
    return (np.broadcast_to(np.float32(gain), size + (3,)).copy(), np.broadcast_to(np.float32(emission), size + (3,)).copy())


def worst(gain, emission, backing, values=None):
    low, high = still.BACKINGS[backing]
    rgba = still.quantize(*still.solve(gain, emission, low, high))
    return max(still.error_on(rgba, gain, emission, v)[1] for v in (values or np.linspace(low, high, 5))), rgba


class FitTests(unittest.TestCase):
    def test_no_effect_is_fully_transparent(self):
        for backing in still.BACKINGS:
            _, rgba = worst(*layers(1, 0), backing)
            self.assertFalse(rgba.any())

    def test_plain_cover_is_exact_on_every_background(self):
        # SRC_ALPHA / INV_SRC_ALPHA: the only kind one PNG represents exactly.
        for alpha in (0.1, 0.5, 0.9, 1.0):
            gain, emission = layers(1 - alpha, np.array([0.8, 0.3, 0.1]) * alpha)
            for backing in still.BACKINGS:
                error, _ = worst(gain, emission, backing, [0, 0.2, 0.5, 1])
                self.assertLessEqual(error, 2.5, (alpha, backing))

    def test_pure_light_stays_visible(self):
        # 1 - mean(Multiply) gives opacity 0 here and loses it completely.
        gain, emission = layers(1, [0.4, 0.2, 0.05])
        _, rgba = worst(gain, emission, "dark")
        self.assertGreater(int(rgba[..., 3].min()), 60)
        self.assertLess(still.error_on(rgba, gain, emission, 0.2)[0], 8)   # dropped light would be off by 102

    def test_fit_matches_brute_force(self):
        rng = np.random.default_rng(3)
        for low, high in still.BACKINGS.values():
            gain, emission = rng.random((1, 12, 3)) * 1.2, rng.random((1, 12, 3)) * 1.5 * (rng.random((1, 12, 1)) > 0.3)
            b = np.linspace(low, high, still.SAMPLES)[:, None, None]
            colour, opacity = still.solve(gain, emission, low, high)
            for i in range(12):
                shown = np.clip(b[:, 0] * gain[0, i] + emission[0, i], 0, 1)
                score = lambda t, c: float((((b[:, 0] * t + c) - shown) ** 2).sum())
                # Per opacity the channels are independent: search each colour on a fine grid.
                best = min(sum(((b[:, 0, 0][:, None] * t + np.linspace(0, 1 - t, 401) - shown[:, k:k + 1]) ** 2).sum(0).min()
                               for k in range(3)) for t in np.linspace(0, 1, 401))
                self.assertLessEqual(score(1 - opacity[0, i, 0], colour[0, i]), best + 2e-4)

    def test_brighter_than_white_and_unequal_channels(self):
        error, rgba = worst(*layers(1, 5), "dark")
        self.assertLessEqual(error, 1)
        self.assertTrue((rgba == 255).all())
        error, _ = worst(*layers([0.2, 0.5, 0.9], [0.3, 0.1, 0.0]), "dark")
        self.assertLessEqual(error, 25)

    def test_each_choice_is_best_on_its_own_background(self):
        rng = np.random.default_rng(7)
        gain, emission = rng.random((32, 32, 3), np.float32), rng.random((32, 32, 3), np.float32) * 0.6
        fitted = {name: still.quantize(*still.solve(gain, emission, *r)) for name, r in still.BACKINGS.items()}
        for name, (low, high) in still.BACKINGS.items():
            errors = {k: still.error_on(v, gain, emission, (low + high) / 2)[0] for k, v in fitted.items()}
            self.assertEqual(min(errors, key=errors.get), name, errors)

    def test_resize_keeps_edge_colour(self):
        # A white disc on nothing: no dark or coloured rim at the edges.
        y, x = np.mgrid[:200, :300]
        disc = ((x - 150) ** 2 + (y - 100) ** 2 < 80 ** 2).astype(np.float64)[..., None]
        colour, opacity = still.shrink(np.repeat(disc, 3, -1), disc, 64)
        rgba = still.quantize(colour, opacity)
        self.assertEqual(rgba.shape, (43, 64, 4))
        visible = rgba[..., 3] > 8
        self.assertTrue(visible.any() and (rgba[visible][:, :3] >= 250).all())
        same = still.shrink(colour, opacity, 4096)
        self.assertIs(same[0], colour)   # never enlarged


class ExportTests(unittest.TestCase):
    width, height = FanOperationTests.width, FanOperationTests.height
    setUp = FanOperationTests.setUp
    write_index = FanOperationTests.write_index
    edge_tile = FanOperationTests.edge_tile
    write_frame = FanOperationTests.write_frame
    decode = FanOperationTests.decode
    make_paced = FanOperationTests.make_paced

    def visible_and_blank(self):
        record = json.loads(self.index.read_bytes())
        shown = [f["index"] for f in record["frames"] if f["tileCount"]]
        blank = [f["index"] for f in record["frames"] if not f["tileCount"]]
        return shown[0], blank[0]

    def test_exports_crops_and_never_replaces(self):
        shown, blank = self.visible_and_blank()
        first = still.export_still(self.index, shown, self.root / "out")
        path = Path(first["file"])
        self.assertEqual(path.parent, self.root / "out" / still.FOLDER)
        with Image.open(path) as image:
            self.assertEqual((image.mode, image.size), ("RGBA", (first["width"], first["height"])))
            self.assertLessEqual(image.width, self.width)
        before = path.read_bytes()
        self.assertEqual(still.export_still(self.index, shown, self.root / "out")["file"], str(path))   # same picture
        path.write_bytes(b"edited by the user")
        again = Path(still.export_still(self.index, shown, self.root / "out")["file"])
        self.assertNotEqual(again, path)
        self.assertEqual((path.read_bytes(), again.read_bytes()), (b"edited by the user", before))
        self.assertFalse(list(path.parent.glob(".*")))
        with self.assertRaisesRegex(ValueError, "没有特效"):
            still.export_still(self.index, blank, self.root / "out")
        for bad in (-1, 10_000):
            with self.assertRaisesRegex(ValueError, "没有第"):
                still.export_still(self.index, bad, self.root / "out")

    def test_packed_raw_data_gives_the_same_picture(self):
        shown, _ = self.visible_and_blank()
        self.make_paced()
        raw = Path(still.export_still(self.index, shown, self.root / "a")["file"]).read_bytes()
        raw_pack.pack(self.index)
        self.assertEqual(Path(still.export_still(self.index, shown, self.root / "b")["file"]).read_bytes(), raw)

    def test_command_line(self):
        shown, blank = self.visible_and_blank()
        run = lambda frame: subprocess.run(
            [sys.executable, "-X", "utf8", str(TOOL), "--index", str(self.index), "--still", str(self.root / "cli"),
             "--still-frame", str(frame), "--still-backing", "mid", "--still-size", "512"],
            capture_output=True, encoding="utf-8")
        good = run(shown)
        self.assertEqual(good.returncode, 0, good.stderr)
        result = json.loads(good.stdout.strip().splitlines()[-1])
        self.assertTrue(Path(result["file"]).is_file())
        self.assertEqual(result["backing"], "mid")
        bad = run(blank)
        self.assertEqual(bad.returncode, 1)
        self.assertIn("没有特效", bad.stderr)


del FanOperationTests   # a base of builders, not tests of this file


if __name__ == "__main__":
    unittest.main()
