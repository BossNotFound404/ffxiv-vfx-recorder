"""A video export works on the recorded tiles alone: it must give what going over the whole picture gives."""
import hashlib
import json
from pathlib import Path
import struct
import sys
import tempfile
import unittest
from unittest import mock

import numpy as np

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
sys.path.insert(0, str(Path(__file__).resolve().parent))
import frame_threads
import pack_fan_operations as ops
import raw_pack
import still_export
import test_video_07
import video_layers

FFMPEG = test_video_07.FFMPEG


class TileTests(unittest.TestCase):
    def setUp(self):
        folder = tempfile.TemporaryDirectory()
        self.addCleanup(folder.cleanup)
        self.root, self.random = Path(folder.name), np.random.default_rng(80)

    def frame(self, w, h, share, kind="mixed", number=0):
        """A stored frame with random tiles, which also hold something beyond the picture."""
        tiles = -(-w // ops.EDGE) * -(-h // ops.EDGE)
        ids = self.random.permutation(tiles)[:round(tiles * share)]
        records = np.zeros(len(ids), ops.TILE)
        records["id"] = ids
        samples = records["samples"]
        samples[..., :3] = 0 if kind == "dark" else self.random.uniform(-0.2, 3, samples.shape[:-1] + (3,))
        samples[..., 3:7] = self.random.uniform(0, 1, samples.shape[:-1] + (4,))
        samples[..., 7] = self.random.integers(0, 16, samples.shape[:-1])
        if kind != "dark":   # gains above 1 are recorded as they are
            samples[..., 4][self.random.random(samples.shape[:-1]) < 0.01] = 1.5
        path = self.root / f"{number}.fanop"
        raw = ops.HEADER.pack(b"FANOP002", w, h, ops.EDGE, len(ids), number, 31 + number) + records.tobytes()
        path.write_bytes(raw)
        return path, {"index": number, "present": 31 + number, "file": path.name, "bytes": len(raw), "tileCount": len(ids)}

    def test_same_pictures_and_numbers_as_the_whole_frame(self):
        number = 0
        for w, h in ((64, 48), (40, 30), (64, 30), (40, 48), (1366, 768)):
            for share in (0, 0.1, 1):
                for kind in ("mixed", "dark"):
                    number += 1
                    path, frame = self.frame(w, h, share, kind, number)
                    emission, gain, trans, digest = ops.decode_frame(path, frame, w, h)
                    emission = np.asarray(emission, np.float32)
                    with self.subTest(size=(w, h), share=share, kind=kind):
                        got, layers, light, area, edge = ops.video_frame(path, frame, w, h, True)
                        self.assertEqual(got, digest)
                        self.assertEqual(edge, ops.EdgeContact.measure(gain, emission))
                        for name, whole in (("multiply", gain), ("add", emission)):
                            self.assertEqual(layers[name], (video_layers.to_rgb48(whole), video_layers.out_of_range(whole)))
                        if not frame["tileCount"]:
                            self.assertIsNone(light)
                            continue
                        self.assertEqual(light, ops.BrightestFrame.light_of(emission))
                        self.assertEqual(area, None if light else ops.BrightestFrame.area_of(emission, gain, trans))

    def test_the_same_frame_is_the_brightest(self):
        w, h = 40, 30
        for kinds in (("mixed",) * 5, ("dark",) * 5, ("dark", "mixed", "dark", "mixed", "mixed")):
            frames = [self.frame(w, h, share, kind, i)[1] for i, (kind, share) in enumerate(zip(kinds, (0.3, 0.6, 1, 0.6, 0.2)))]
            same = (self.root / frames[2]["file"]).read_bytes()[ops.HEADER.size:]   # once more: the first one stays
            (self.root / "5.fanop").write_bytes(ops.HEADER.pack(b"FANOP002", w, h, ops.EDGE, frames[2]["tileCount"], 5, 36) + same)
            frames.append(dict(frames[2], index=5, present=36, file="5.fanop"))
            whole, tiles = ops.BrightestFrame(self.root, w, h), ops.BrightestFrame(self.root, w, h)
            for frame in frames:
                path = self.root / frame["file"]
                whole.add(frame, *ops.decode_frame(path, frame, w, h)[:3])
                tiles.add_measured(frame, *ops.video_frame(path, frame, w, h, True)[2:4])
            self.assertIsNotNone(whole.index)
            self.assertEqual((tiles.index, tiles.light, tiles.problem), (whole.index, whole.light, whole.problem))

    def test_no_memory_for_the_brightest_frame_does_not_end_the_export(self):
        path, frame = self.frame(64, 48, 0.5)
        search = ops.BrightestFrame(self.root, 64, 48)
        with mock.patch.object(ops.BrightestFrame, "light_of", side_effect=MemoryError("full")):
            _, layers, light, area, _ = ops.video_frame(path, frame, 64, 48, True)
        self.assertEqual(len(layers["add"][0]), 64 * 48 * 6)
        search.add_measured(frame, light, area)
        self.assertIsNone(search.index)
        self.assertIn("full", search.problem)

    def test_only_the_outermost_pixels_count_as_the_edge(self):
        w, h = 40, 30
        gain, emission = np.ones((h, w, 3), np.float32), np.zeros((h, w, 3), np.float32)
        gain[1:-1, 1:-1], emission[1:-1, 1:-1] = 0, 1
        self.assertEqual(ops.EdgeContact.measure(gain, emission), (0, 0))
        for place in ((0, 7), (h - 1, 7), (9, 0), (9, w - 1)):
            for layer, empty, value, level in ((gain, 1, 0.75, 0.25), (emission, 0, 0.5, 0.5), (gain, 1, 1.5, 0), (emission, 0, 9, 1)):
                layer[place][1] = value
                with self.subTest(place=place, value=value):
                    pixels, strongest = ops.EdgeContact.measure(gain, emission)
                    self.assertAlmostEqual(strongest, level, 4)
                    self.assertEqual(pixels, 1 if level else 0)
                layer[place][1] = empty

    def test_every_frame_is_asked_whether_it_reaches_the_edge(self):
        contact = ops.EdgeContact(1440)
        for pixels, strongest in ((0, 0), (0, 0.04), (300, 0.1), (16, 0.6), (0, 0)):
            contact.add(pixels, strongest)
        self.assertEqual(contact.report(), {"visibleFrames": 2, "strongest": 0.6})

    def test_what_nobody_would_miss_is_no_contact(self):
        w, h = 2560, 1440
        for wide, strength, frames in ((600, 9 / 255, 0), (7, 1, 0), (170, 21 / 255, 1), (70, 0.4, 1)):   # as recorded
            gain, emission = np.ones((h, w, 3), np.float32), np.zeros((h, w, 3), np.float32)
            emission[0, 500:500 + wide, 0] = strength
            contact = ops.EdgeContact(h)
            contact.add(*ops.EdgeContact.measure(gain, emission))
            with self.subTest(wide=wide, strength=strength):
                self.assertEqual(contact.report()["visibleFrames"], frames)

    def test_a_damaged_frame_is_refused(self):
        path, frame = self.frame(64, 48, 0.5)
        raw = bytearray(path.read_bytes())
        struct.pack_into("<e", raw, ops.HEADER.size + 4, float("nan"))
        path.write_bytes(raw)
        with self.assertRaisesRegex(ValueError, "Nonfinite"):
            ops.video_frame(path, frame, 64, 48, True)

    def test_results_keep_their_order_and_an_error_stops_the_rest(self):
        self.assertEqual(list(frame_threads.in_order(lambda n: n * n, range(50), 4)), [n * n for n in range(50)])
        self.assertEqual(list(frame_threads.in_order(str, [], 4)), [])
        started = []

        def work(n):
            started.append(n)
            if n == 3:
                raise ValueError("three")
            return n
        with self.assertRaisesRegex(ValueError, "three"):
            list(frame_threads.in_order(work, range(1000), 2))
        self.assertLess(len(started), 20)

    def test_large_frames_get_fewer_threads(self):
        with mock.patch.object(frame_threads.os, "cpu_count", return_value=24):
            self.assertEqual([frame_threads.workers(size << 20) for size in (0, 100, 300, 640, 4000)], [6, 6, 5, 2, 1])
        with mock.patch.object(frame_threads.os, "cpu_count", return_value=4):
            self.assertEqual(frame_threads.workers(1 << 20), 2)

    def test_the_preview_is_the_same_in_parts(self):
        gain, emission = self.random.uniform(0, 1, (90, 70, 3)).astype(np.float32), self.random.uniform(0, 1, (90, 70, 3)).astype(np.float32)
        gain[:20], emission[:20] = 1, 0
        whole = still_export.solve(gain, emission, 0.05, 0.35)
        with mock.patch.object(still_export, "CHUNK", 777):
            parts = still_export.solve(gain, emission, 0.05, 0.35)
        for a, b in zip(whole, parts):
            np.testing.assert_array_equal(a, b)
        self.assertFalse(whole[1][:20].any())

    def test_stopping_the_check_of_an_archive_leaves_no_file_open(self):
        frames = []
        for i in range(12):
            path, frame = self.frame(64, 48, 0.8, number=i)
            path.rename(self.root / f"take.json.frame-{i}.fanop")
            frames.append(dict(frame, file=f"take.json.frame-{i}.fanop"))
        index = self.root / "take.json"
        index.write_text(json.dumps({"schema": raw_pack.RECORDING_SCHEMAS[0], "frames": frames}), encoding="utf-8")
        before = {p.name: p.read_bytes() for p in self.root.iterdir()}

        def stop(phase, done, total):
            if (phase, done) == ("verify", 3):
                raise KeyboardInterrupt
        with self.assertRaises(KeyboardInterrupt):
            raw_pack.pack(index, stop)
        self.assertEqual({p.name: p.read_bytes() for p in self.root.iterdir()}, before)
        seen = []
        raw_pack.pack(index, lambda *step: seen.append(step))
        self.assertEqual([step for step in seen if step[0] == "verify"], [("verify", i, 12) for i in range(1, 13)])
        self.assertEqual([raw_pack.frame_bytes(self.root / f["file"]) for f in frames], [before[f["file"]] for f in frames])


@unittest.skipIf(FFMPEG is None, "ffmpeg is not installed")
class ExportTests(unittest.TestCase):
    width, height = test_video_07.Release07Tests.width, test_video_07.Release07Tests.height
    setUp = test_video_07.Release07Tests.setUp
    write_index = test_video_07.Release07Tests.write_index
    edge_tile = test_video_07.Release07Tests.edge_tile
    write_frame = test_video_07.Release07Tests.write_frame
    make_paced = test_video_07.Release07Tests.make_paced
    generic = test_video_07.Release07Tests.generic

    def export(self, name, **more):
        out = self.root / name
        report = ops.export(self.index, out, 60, formats=["h264", "prores"], ffmpeg=FFMPEG, find_brightest=True, **more)
        report["performance"] = None
        return report, {p.name: hashlib.sha256(p.read_bytes()).hexdigest() for p in (out / "03-video").iterdir()}

    def test_a_whole_export_is_the_same_file_by_file(self):
        self.generic()
        with mock.patch.object(ops, "decode_frame", side_effect=AssertionError("the whole picture")):
            fast, videos = self.export("tiles")
        whole, expected = self.export("whole", coverage=True)   # a coverage sequence still needs every pixel
        self.assertEqual(videos, expected)
        self.assertEqual(len(videos), 4)
        self.assertEqual(set(fast["edge"]), {"visibleFrames", "strongest"})
        for report in (fast, whole):
            for key in ("coverageWritten", "integrity"):
                report.pop(key)
        self.assertEqual(json.dumps(fast, sort_keys=True), json.dumps(whole, sort_keys=True))

    def test_a_damaged_frame_leaves_no_export(self):
        self.generic()
        path = self.root / self.record["frames"][2]["file"]
        raw = bytearray(path.read_bytes())
        struct.pack_into("<e", raw, ops.HEADER.size + 4, float("nan"))
        path.write_bytes(raw)
        with self.assertRaisesRegex(ValueError, "Nonfinite"):
            self.export("tiles")
        self.assertFalse((self.root / "tiles").exists())
        self.assertFalse(list(self.root.glob(".fanop-*")))


if __name__ == "__main__":
    unittest.main()
