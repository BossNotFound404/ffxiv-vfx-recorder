"""Loops of lasting effects: where to join them, the fade, and the videos made from a recording."""
import json
from pathlib import Path
import subprocess
import sys
import unittest

import numpy as np
from PIL import Image

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
sys.path.insert(0, str(Path(__file__).resolve().parent))
import loop_export as loop  # noqa: E402
import raw_pack  # noqa: E402
import test_fan_operations  # noqa: E402  (imported as a module: its own tests are not rerun here)
import video_layers  # noqa: E402
from export_fan_ae import export_paced  # noqa: E402
from pack_fan_operations import GENERIC_SCHEMA  # noqa: E402

FFMPEG = video_layers.find_ffmpeg()[0]
TOOL = Path(loop.__file__).with_name("export_fan_ae.py")


def compared(pictures):
    """The two tables find() works on, from one row of values per frame."""
    x = np.asarray(pictures, np.float64)
    return np.sqrt(((x[:, None] - x[None]) ** 2).mean(-1)), np.sqrt((x ** 2).mean(-1))


def ring(count, period, appear=10, cells=40):
    """Something that comes up and then goes round."""
    angle = np.arange(cells) / cells
    rows = [60 * (1 + np.cos(2 * np.pi * (angle - t / period))) for t in range(count)]
    return np.asarray(rows) * np.clip(np.arange(count) / appear, 0, 1)[:, None]


class FindTests(unittest.TestCase):
    def test_a_turning_effect_loops_after_whole_turns(self):
        found = loop.find(*compared(ring(240, 50)), 60)
        self.assertTrue(found)
        for at in found:
            self.assertEqual((at["end"] - at["start"]) % 50, 0)
            self.assertEqual(at["quality"], "close")
            self.assertGreaterEqual(at["start"], 10)     # it has come up
            self.assertLess(at["end"], 240)
        lengths = [at["end"] - at["start"] for at in found]
        self.assertEqual(lengths, sorted(set(lengths), reverse=True))   # of equally good ones the longest repeats least
        self.assertLessEqual(len(found), loop.MOST)

    def test_an_imperfect_match_says_so(self):
        rng = np.random.default_rng(1)
        clean = ring(240, 50)
        quality = lambda noise: loop.find(*compared(clean + noise * rng.standard_normal(clean.shape)), 60)[0]["quality"]
        self.assertEqual(quality(0), "close")
        drift = clean * np.linspace(1, 1.6, 240)[:, None]   # the same movement, but never the same brightness
        self.assertIn(loop.find(*compared(drift), 60)[0]["quality"], ("slight", "visible"))

    def test_an_effect_that_ends_has_none(self):
        rng = np.random.default_rng(2)
        x = np.zeros((240, 40))
        x[40:110] = np.cumsum(rng.standard_normal((70, 40)) * 9, 0) + 80   # nothing, a burst, nothing
        self.assertEqual(loop.find(*compared(x), 60), [])

    def test_playing_the_whole_effect_again_is_no_loop(self):
        # Faint at first, then wild, then gone: its faint beginning is nearer to nothing than two wild frames
        # are to each other, so "from the beginning until it is gone" fitted well.
        rng = np.random.default_rng(4)
        fading = np.interp(np.arange(240), (0, 5, 60, 120, 160, 175), (0, 12, 14, 100, 90, 0))
        for loud in (fading, np.maximum(fading, np.where(np.arange(240) > 100, 8, 0))):   # gone, or a trace is left
            for at in loop.find(*compared(loud[:, None] * rng.standard_normal((240, 40))), 60):
                self.assertGreater(min(loud[at["start"]], loud[at["end"] - 1]), 20, at)

    def test_a_lasting_effect_recorded_to_its_end_still_loops(self):
        x = ring(300, 50)
        x[250:] = 0
        found = loop.find(*compared(x), 60)
        self.assertTrue(found)
        self.assertTrue(all(at["end"] <= 250 and (at["end"] - at["start"]) % 50 == 0 for at in found), found)

    def test_an_effect_that_only_grows_has_none(self):
        self.assertEqual(loop.find(*compared(np.outer(np.linspace(0, 200, 240), np.ones(40))), 60), [])

    def test_something_that_does_not_move_loops_anywhere(self):
        found = loop.find(*compared(np.full((240, 40), 90.0)), 60)
        self.assertEqual(found[0]["quality"], "close")
        self.assertGreater(found[0]["end"] - found[0]["start"], 60)

    def test_nothing_and_too_little(self):
        self.assertEqual(loop.find(*compared(np.zeros((240, 40))), 60), [])
        self.assertEqual(loop.find(*compared(ring(30, 10)), 60), [])


class BlendTests(unittest.TestCase):
    def test_fading_the_layers_fades_the_picture(self):
        rng = np.random.default_rng(3)
        m1, m2, a1, a2 = rng.integers(0, 65536, (4, 5000), "<u2")
        b = 0.3
        for step in range(1, 16):
            w = step / 16
            m = np.frombuffer(loop.blend(m1.tobytes(), m2.tobytes(), step, 16), "<u2").astype(float)
            a = np.frombuffer(loop.blend(a1.tobytes(), a2.tobytes(), step, 16), "<u2").astype(float)
            wanted = (b * m1 + a1) * (1 - w) + (b * m2 + a2) * w
            self.assertLessEqual(float(np.abs(b * m + a - wanted).max()), 0.66)


@unittest.skipIf(FFMPEG is None, "ffmpeg is not installed")
class ExportTests(unittest.TestCase):
    width, height = 32, 18
    COUNT, PERIOD = 100, 40
    base = test_fan_operations.FanOperationTests
    setUp_index, write_index, edge_tile = base.setUp, base.write_index, base.edge_tile
    write_frame, decode, make_paced = base.write_frame, base.decode, base.make_paced

    def setUp(self):
        self.setUp_index()
        n = self.COUNT
        self.make_paced(ticks=tuple(i * 1000 for i in range(1, 2 * n)),
                        slots=tuple(i // 2 if i % 2 == 0 else None for i in range(2 * n - 1)))
        self.record.update(schema=GENERIC_SCHEMA, genericKeys=["0123456789abcdef"],
                           layerModel="affine_rgb_black_white_plates_gray_check", manualStopMode=True,
                           requestedFrames=n, requestedFrameCount=n, frameCount=n, stopReason="user",
                           missingRequestedFrames=0, autoStart=False, processId=12, sessionShot=1, requestToken="loop")
        for i, frame in enumerate(self.record["frames"]):
            tile = np.zeros((16, 16, 8), "<f2")
            tile[..., 7] = 15
            phase = 2 * np.pi * (i / self.PERIOD - np.arange(16) / 16)
            tile[..., 0] = 0.3 + 0.2 * np.cos(phase) + i / 2000   # turns, and slowly gets brighter
            tile[..., 4] = 0.4 + 0.3 * np.sin(phase)              # darkens what is behind it
            self.write_frame(i, [(0, tile)] if i >= 3 else [])
            frame.update(addDraws=int(i >= 3), coverageDraws=0, screenDraws=0, genericDraws=int(i >= 3), affineMismatch=False)
        self.record["matchedTarget"] = True
        self.write_index()
        self.out = self.root / "x-generic-AE"
        self.report = export_paced(self.index, self.out, formats=["h264"])

    def pictures(self, path):
        raw = subprocess.run([str(FFMPEG), "-v", "error", "-i", str(path), "-f", "rawvideo", "-pix_fmt", "rgb48le", "-"],
                             capture_output=True, check=True).stdout
        return np.frombuffer(raw, "<u2").reshape(-1, self.height, self.width, 3) / 65535

    def layers(self, i):
        emission, gain, _, _ = self.decode(i)
        return np.clip(gain, 0, 1).astype(float), np.clip(np.asarray(emission, np.float32), 0, 1).astype(float)

    def snapshot(self):
        return {p.relative_to(self.out).as_posix(): p.read_bytes() for p in self.out.rglob("*")
                if p.is_file() and not p.relative_to(self.out).parts[0].startswith("05-")}

    def test_find_works_on_the_recording(self):
        answer = loop.find_loops(self.index, self.out)
        self.assertEqual({(at["end"] - at["start"]) % self.PERIOD for at in answer["loops"]}, {0})
        self.assertEqual({at["fade"] for at in answer["loops"]}, {15})
        self.assertIsNone(answer["reason"])
        self.assertNotIn("preview", answer)

    def test_small_pictures_to_look_at_before_making_one(self):
        folder = self.root / "look"
        answer = loop.find_loops(self.index, self.out, folder)
        look, timeline = answer["preview"], answer["timeline"]
        self.assertEqual((answer["fps"], len(timeline)), (60, len(self.report["timelineSourceIndices"])))
        self.assertEqual(sorted(p.name for p in folder.iterdir()), sorted(look["sheets"]))
        per_sheet = look["columns"] * look["rows"]
        self.assertEqual(len(look["sheets"]), -(-len(self.report["sourceFrames"]) // per_sheet))
        sheets = [np.asarray(Image.open(folder / name).convert("RGB"), np.float64) for name in look["sheets"]]
        for sheet in sheets:
            self.assertEqual(sheet.shape, (look["rows"] * look["height"], look["columns"] * look["width"], 3))
        level = []
        for tick in (0, 30, 50, 60, 90):
            at = timeline[tick]
            row, column = divmod(at % per_sheet, look["columns"])
            cell = sheets[at // per_sheet][row * look["height"]:(row + 1) * look["height"], column * look["width"]:(column + 1) * look["width"]]
            gain, emission = self.layers(tick)
            shown = np.clip(loop.BACKGROUND * gain[:16, :16] + emission[:16, :16], 0, 1).mean((0, 1)) * 255
            self.assertLess(float(np.abs(cell.mean((0, 1)) - shown).max()), 2.5, tick)
            level.append(cell.mean())
        self.assertGreater(max(level) - min(level), 5)      # frame 0 is empty, the others are not

    def test_why_there_is_none(self):
        for i in range(self.COUNT):
            if i > 40:
                self.write_frame(i, [])
                self.record["frames"][i].update(addDraws=0, genericDraws=0)
        self.write_index()
        out = self.root / "ends"
        export_paced(self.index, out, formats=["h264"])
        self.assertEqual({k: loop.find_loops(self.index, out)[k] for k in ("loops", "reason")}, {"loops": [], "reason": "ends"})

    def test_leftovers_of_a_stopped_run_are_cleared(self):
        import os, time
        old, new, own = self.out / ".loop-old", self.out / ".loop-new", self.out / "loop-mine"
        for folder in (old, new, own):
            folder.mkdir()
            (folder / "x").write_text("x")
        os.utime(old, (time.time() - 7200,) * 2)
        loop.export_loop(self.index, self.out, 45, 85)
        self.assertEqual([p.exists() for p in (old, new, own)], [False, True, True])

    def test_videos_run_in_and_then_repeat(self):
        before = self.snapshot()
        start, end, fade = 45, 85, 15
        made = loop.export_loop(self.index, self.out, start, end, formats=["prores"])
        folder = Path(made["folder"])
        self.assertEqual(folder.parent, self.out)
        self.assertEqual(self.snapshot(), before)          # the take itself is left alone
        self.assertEqual((made["start"], made["end"], made["fade"]), (start, end, fade))
        for part, first in (("起势加循环", 0), ("循环段", start)):
            for number, layer in enumerate(("multiply", "add")):
                shown = self.pictures(folder / "03-video" / f"{part}_{layer}.mov")
                self.assertEqual(len(shown), end - first)
                for tick in range(first, end):
                    wanted = self.layers(tick)[number]
                    step = tick - (end - fade) + 1
                    if step > 0:
                        wanted = wanted * (1 - step / (fade + 1)) + self.layers(tick - (end - start))[number] * step / (fade + 1)
                    self.assertLess(float(np.abs(shown[tick - first] - wanted).mean()), 0.004, (part, layer, tick))
        self.assertFalse([p for p in self.out.iterdir() if p.name.startswith(".")])

    def test_another_loop_does_not_replace_the_first(self):
        first = Path(loop.export_loop(self.index, self.out, 45, 85)["folder"])
        kept = {p: p.read_bytes() for p in first.rglob("*") if p.is_file()}
        second = Path(loop.export_loop(self.index, self.out, 50, 90)["folder"])
        self.assertNotEqual(first, second)
        self.assertEqual({p: p.read_bytes() for p in first.rglob("*") if p.is_file()}, kept)

    def test_script_and_record_carry_the_loop(self):
        folder = Path(loop.export_loop(self.index, self.out, 45, 85)["folder"])
        text = (folder / loop.IMPORTER).read_text(encoding="utf-8-sig")
        config = json.loads(text.split("var cfg = ", 1)[1].split(";\n", 1)[0])
        self.assertEqual(config["loop"], {"start": 45, "end": 85, "seconds": loop.COMP_SECONDS})
        self.assertEqual((config["previewFrames"], config["previewFps"], config["exr"]), (85, 60, None))
        for rel in config["video"]["h264"].values():
            self.assertTrue((folder / rel).is_file())
        record = json.loads((folder / loop.RECORD).read_bytes())
        self.assertEqual((record["schema"], record["start"], record["end"]), (loop.SCHEMA, 45, 85))
        self.assertEqual(record["compSeconds"], loop.COMP_SECONDS)     # for the sounds that go on with it
        self.assertEqual(record["nativeIndexSha256"], self.report["nativeIndexSha256"])
        self.assertIn("循环段", (folder / "说明.txt").read_text(encoding="utf-8-sig"))

    def test_a_start_near_the_beginning_shortens_the_fade(self):
        self.assertEqual(loop.export_loop(self.index, self.out, 6, 46)["fade"], 6)

    def test_refusals_leave_nothing_behind(self):
        before = sorted(p.name for p in self.out.iterdir())
        for start, end in ((-1, 40), (40, 40), (50, 40), (0, 40), (40, self.COUNT + 1), (40, 45)):
            with self.assertRaises(ValueError, msg=(start, end)):
                loop.export_loop(self.index, self.out, start, end)
        report = json.loads((self.out / "sequence.json").read_bytes())
        (self.out / "sequence.json").write_text(json.dumps({**report, "nativeIndexSha256": "0" * 64}), encoding="utf-8")
        with self.assertRaisesRegex(ValueError, "不符"):
            loop.export_loop(self.index, self.out, 45, 85)
        (self.out / "sequence.json").write_text(json.dumps(report), encoding="utf-8")
        with self.assertRaisesRegex(ValueError, "ffmpeg"):
            loop.export_loop(self.index, self.out, 45, 85, ffmpeg_path=str(self.root / "missing.exe"))
        self.assertEqual(sorted(p.name for p in self.out.iterdir()), before)

    def test_packed_and_deleted_raw_data(self):
        raw_pack.pack(self.index)
        self.assertTrue(loop.find_loops(self.index, self.out)["loops"])
        loop.export_loop(self.index, self.out, 45, 85)
        raw_pack.delete_raw(self.index)
        with self.assertRaises(raw_pack.RawDataDeleted):
            loop.find_loops(self.index, self.out)

    def test_command_line(self):
        run = lambda *more: subprocess.run([sys.executable, "-X", "utf8", str(TOOL), "--index", str(self.index), *more],
                                           capture_output=True, encoding="utf-8")
        listed = run("--find-loops", str(self.out), "--loop-preview", str(self.root / "look"))
        self.assertEqual(listed.returncode, 0, listed.stderr)
        answer = json.loads(listed.stdout)
        first = answer["loops"][0]
        self.assertTrue((self.root / "look" / answer["preview"]["sheets"][0]).is_file())
        made = run("--loop", str(self.out), "--loop-start", str(first["start"]), "--loop-end", str(first["end"]), "--formats", "h264")
        self.assertEqual(made.returncode, 0, made.stderr)
        self.assertTrue(Path(json.loads(made.stdout)["folder"]).is_dir())
        bad = run("--loop", str(self.out), "--loop-start", "40", "--loop-end", "40", "--formats", "h264")
        self.assertEqual(bad.returncode, 1)
        self.assertIn("未能做成循环", bad.stderr)


if __name__ == "__main__":
    unittest.main()
