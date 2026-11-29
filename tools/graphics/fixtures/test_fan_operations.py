"""Offline regressions for native full-viewport operation capture and export."""

import hashlib
import json
from copy import deepcopy
from pathlib import Path
import struct
from tempfile import TemporaryDirectory
import unittest

import numpy as np
import OpenEXR
from PIL import Image

from export_fan_ae import export_paced
from operation_review import review
from pack_fan_operations import (cycle_bounds, decode_frame, export, inspect_index, preview_timing,
                                 refresh_paced_preview)
from pack_terrain_fan import ASSET, ASSET_SHA256


class FanOperationTests(unittest.TestCase):
    width, height = 19, 17

    def test_only_selects_whole_measured_effect(self):
        def draws(tiles):
            return {"tileCount": tiles, "coverageDraws": int(tiles > 1),
                    "screenDraws": int(tiles > 0), "addDraws": int(tiles > 1)}

        recording = [draws(n) for n in (18, 13, 0, 0, 8, 5, 1, 0, 0, 19)]
        self.assertEqual(cycle_bounds(recording), (3, 7))
        with self.assertRaises(ValueError):
            cycle_bounds(recording[:-3])
        with self.assertRaises(ValueError):
            cycle_bounds([draws(0), draws(1), draws(0)])

    def setUp(self):
        work = TemporaryDirectory()
        self.addCleanup(work.cleanup)
        self.root = Path(work.name)
        self.index = self.root / "capture.json"
        self.record = {
            "schema": "fan-native-operation-sequence-v2",
            "captureExtent": "full_target",
            "status": "complete",
            "asset": ASSET,
            "assetSha256": ASSET_SHA256,
            "fullTargetWidth": self.width,
            "fullTargetHeight": self.height,
            "requestedFrames": 4,
            "observedFrames": 4,
            "faultPresent": 0,
            "qpcFrequency": 1000,
            "armQpc": 990,
            "armPresent": 30,
            "hostExecutable": "fixture.exe",
            "frames": [],
        }
        for i, qpc in enumerate((1000, 1025, 1026, 1340)):
            path = self.root / f"{self.index.name}.frame-{i}.fanop"
            self.record["frames"].append({"index": i, "present": 31 + i, "qpc": qpc, "file": path.name})
            self.write_frame(i, [] if i in (0, 1) else [(3, self.edge_tile(i))])
        self.write_index()

    def write_index(self):
        self.index.write_text(json.dumps(self.record), encoding="utf-8")

    def edge_tile(self, emission):
        tile = np.zeros((16, 16, 8), dtype="<f2")
        tile[..., 7] = 15
        tile[0, 2] = [emission, 0.3333, 0.00006103515625, 0.25, 0.5, 0.00006103515625, 0, 13]
        # This sample is outside the viewport and must never leak into it.
        tile[1, 2] = [12, 12, 12, 0, 0, 0, 0, 15]
        return tile

    def write_frame(self, i, tiles):
        frame = self.record["frames"][i]
        raw = struct.pack("<8s6I", b"FANOP002", self.width, self.height, 16, len(tiles), i, frame["present"])
        raw += b"".join(struct.pack("<I", tile_id) + tile.tobytes() for tile_id, tile in tiles)
        (self.root / frame["file"]).write_bytes(raw)
        frame.update(bytes=len(raw), tileCount=len(tiles))

    def decode(self, i):
        frame = self.record["frames"][i]
        return decode_frame(self.root / frame["file"], frame, self.width, self.height)

    def make_paced(self, ticks=(1000, 2000, 3000, 4000, 5000, 6000, 7000),
                   slots=(0, None, 1, None, 2, None, 3), missed=0):
        arm_qpc = 10000
        count = sum(slot is not None for slot in slots)
        self.record.update(
            samplingMode="paced_qpc", qpcFrequency=120000, armQpc=arm_qpc,
            observedGamePresents=len(ticks), requestedFrames=count, observedFrames=count,
            sampleGrid={"originQpc": arm_qpc, "rate": 60, "earlyToleranceQpcTicks": 120,
                        "missedSlots": missed, "maxObservedPresents": 16 * count + 128,
                        "maxElapsedQpcTicks": 120000 * (15 + (count + 59) // 60)},
            frames=[{"index": i, "file": f"{self.index.name}.frame-{i}.fanop"} for i in range(count)],
        )
        ledger = [{"present": 31 + i, "qpc": arm_qpc + tick, "scheduleSlot": slot}
                  for i, (tick, slot) in enumerate(zip(ticks, slots))]
        self.record["observedPresents"] = ledger
        previous_qpc = arm_qpc
        i = 0
        for row in ledger:
            if row["scheduleSlot"] is not None:
                frame = self.record["frames"][i]
                frame.update(row, selectionQpc=previous_qpc, coverageDraws=int(i == 1),
                             screenDraws=int(i in (1, 2)), addDraws=int(i == 1))
                self.write_frame(i, [(3, self.edge_tile(i))] if i in (1, 2) else [])
                i += 1
            previous_qpc = row["qpc"]
        self.write_index()

    def test_paced_second_records_60_distinct_frames_from_120_hz(self):
        # The arm Present and these 119 consecutive observations span one nominal second.
        self.make_paced(ticks=tuple(i * 1000 for i in range(1, 120)),
                        slots=tuple(i // 2 if i % 2 == 0 else None for i in range(119)))
        index, frequency, _ = inspect_index(self.index)
        self.assertEqual(frequency, 120000)
        self.assertEqual(index["observedGamePresents"] + 1, 120)
        self.assertEqual(len(index["frames"]), 60)
        self.assertEqual([frame["present"] for frame in index["frames"]], list(range(31, 150, 2)))

    def make_manual(self):
        self.make_paced()
        self.record.update(manualStopMode=True, requestedFrames=32, requestedFrameCount=32, frameCount=4,
                           stopReason="user", matchedTarget=True, missingRequestedFrames=0,
                           processId=12, sessionShot=1, requestToken="fixture-review")
        self.record["sampleGrid"]["maxObservedPresents"] = 16 * 32 + 128
        self.write_index()

    def test_review_and_single_frame_manual_trim_keep_native_data(self):
        self.make_manual()
        raw = {p: hashlib.sha256(p.read_bytes()).hexdigest() for p in self.root.iterdir()}
        preview = self.root / "review.json"
        plan = review(self.index, preview, inspect_index, fan=True)
        self.assertEqual((plan["suggestedFirst"], plan["suggestedLast"], plan["brightest"]), (0, 3, 2))
        self.assertEqual((plan["firstActive"], plan["lastActive"]), (1, 2))
        self.assertEqual(plan["frames"][1]["bounds"], [18, 16, 19, 17])
        self.assertEqual([row["qpc"] for row in plan["frames"]], [11000, 13000, 15000, 17000])
        self.assertEqual(plan["durationSeconds"], 4 / 60)
        with Image.open(self.root / plan["previewFile"]) as sheet:
            self.assertGreater(sheet.width, 700)
        with Image.open(self.root / plan["scrubSheets"][0]) as sheet:
            self.assertEqual(sheet.size, (1152, 648))
            self.assertFalse(np.array_equal(np.asarray(sheet.crop((0, 0, 192, 108))),
                                            np.asarray(sheet.crop((192, 0, 384, 108)))))
        self.assertEqual(plan["scrubSheets"], review(self.index, preview, inspect_index, fan=True)["scrubSheets"])
        output = self.root / "single"
        result = export_paced(self.index, output, 2, 2, preview, precision="full", crop=False, coverage=True)
        self.assertEqual(result["sourceRangeInclusive"], [2, 2])
        self.assertFalse(result["wholeCycle"])
        self.assertEqual(result["sourceFrames"][0]["qpc"], 15000)
        self.assertEqual(result["timelineSourceIndices"], [0])
        self.assertEqual(result["sourceFrames"][0]["sha256"], plan["frames"][2]["sha256"])
        expected_add, expected_gain, expected_trans, _ = self.decode(2)
        for name, expected in [("01-multiply/multiply_000001.exr", expected_gain),
                               ("02-add/add_000001.exr", expected_add)]:
            with OpenEXR.File(str(output / name)) as image:
                np.testing.assert_array_equal(image.channels()["RGB"].pixels, expected)
        with Image.open(output / "coverage/coverage_000001.png") as mask:
            np.testing.assert_array_equal(np.asarray(mask), np.rint((1 - expected_trans) * 65535))
        self.assertEqual(raw, {p: hashlib.sha256(p.read_bytes()).hexdigest() for p in raw})
        self.write_frame(2, [(3, self.edge_tile(3))])
        with self.assertRaisesRegex(ValueError, "预览不一致"):
            export_paced(self.index, self.root / "changed", 1, 2, preview)
        self.assertFalse((self.root / "changed").exists())

    def test_manual_shorter_than_budget_does_not_require_a_complete_cycle(self):
        self.make_manual()
        self.record["frames"][3].update(screenDraws=1)
        self.write_frame(3, [(3, self.edge_tile(3))])
        self.write_index()
        plan = review(self.index, self.root / "partial.json", inspect_index, fan=True)
        self.assertEqual((plan["suggestedFirst"], plan["suggestedLast"]), (0, 3))
        self.assertIn("部分", plan["selectionReason"])
        self.assertEqual(export_paced(self.index, self.root / "partial-export")["sourceRangeInclusive"], [0, 3])
        for first, last in ((-1, 1), (1, 4), (2, 1), (0, 0)):
            with self.subTest(first=first, last=last), self.assertRaises(ValueError):
                export_paced(self.index, self.root / "bad-range", first, last)
        self.assertFalse((self.root / "bad-range").exists())

    def test_manual_finish_guards_and_idle_takes(self):
        self.make_manual()
        original = deepcopy(self.record)
        for change in (dict(stopReason="limit"), dict(frameCount=32), dict(requestedFrameCount=3),
                       dict(manualStopMode="yes"), dict(missingRequestedFrames=28), dict(matchedTarget=False)):
            with self.subTest(change=change), self.assertRaises(ValueError):
                self.record = {**original, **change}
                self.write_index()
                inspect_index(self.index)
        self.record = original
        self.record["matchedTarget"] = False
        for i, frame in enumerate(self.record["frames"]):
            frame.update(coverageDraws=0, screenDraws=0, addDraws=0)
            self.write_frame(i, [])
        self.write_index()
        self.assertFalse(inspect_index(self.index)[0]["matchedTarget"])
        with self.assertRaisesRegex(ValueError, "没有可见"):
            review(self.index, self.root / "empty.json", inspect_index, fan=True)
        self.assertFalse((self.root / "empty.json").exists())
        with self.assertRaisesRegex(ValueError, "没有可见"):
            export_paced(self.index, self.root / "empty-export", 0, 3)

    def test_incomplete_auto_trigger_can_be_reviewed_without_borrowing_a_later_cycle(self):
        self.make_paced(ticks=tuple(range(1000, 10001, 1000)), slots=(0, 1, None, 2, None, 3, None, 4, None, 5))
        self.record.update(autoStart=True, requestPresent=12, triggerPresent=32, processId=12, sessionShot=1,
                           requestToken="fixture-incomplete-auto")
        for i, frame in enumerate(self.record["frames"]):
            active = i in (1, 3, 4)
            frame.update(coverageDraws=int(active), addDraws=int(active and i != 1), screenDraws=int(active))
            self.write_frame(i, [(3, self.edge_tile(i))] if active else [])
        self.write_index()
        with self.assertRaisesRegex(ValueError, "No whole fan cycle"):
            export_paced(self.index, self.root / "automatic")
        preview = self.root / "review.json"
        plan = review(self.index, preview, inspect_index, fan=True)
        self.assertIn("未录到完整", plan["selectionReason"])
        self.assertEqual((plan["suggestedFirst"], plan["suggestedLast"]), (0, 2))
        result = export_paced(self.index, self.root / "explicit", 3, 4, preview)
        self.assertEqual(result["sourceRangeInclusive"], [3, 4])
        self.assertFalse(result["wholeCycle"])

    def test_review_atlas_page_boundary_uses_raw_source_indices(self):
        self.make_paced(ticks=tuple(2000 * i for i in range(1, 39)), slots=tuple(range(38)))
        self.record["frames"][36].update(screenDraws=1)
        self.write_frame(36, [(3, self.edge_tile(10))])
        self.write_index()
        plan = review(self.index, self.root / "pages.json", inspect_index, fan=True)
        self.assertEqual((len(plan["scrubSheets"]), plan["brightest"]), (2, 36))
        with (Image.open(self.root / plan["scrubSheets"][0]) as sheet1,
              Image.open(self.root / plan["scrubSheets"][1]) as sheet2):
            blank = sheet1.crop((0, 0, 192, 108))
            self.assertFalse(np.array_equal(np.asarray(blank), np.asarray(sheet2.crop((0, 0, 192, 108)))))
            np.testing.assert_equal(np.asarray(blank), np.asarray(sheet2.crop((192, 0, 384, 108))))

    def test_paced_60_from_120_hz_keeps_each_selected_present_and_whole_cycle(self):
        self.make_paced()
        output = self.root / "paced"
        report = export(self.index, output, 60, whole_cycle=True)
        self.assertEqual(report["sourceRangeInclusive"], [0, 3])
        self.assertEqual(report["samplingMode"], "paced_qpc")
        self.assertEqual(report["observedPresents"], self.record["observedPresents"])
        self.assertEqual(report["intentionalUnselectedPresents"], 3)
        self.assertEqual(report["intentionalUnselectedPresentsInSourceRange"], 3)
        self.assertEqual(report["previewTiming"], "native_schedule_slots")
        self.assertEqual(report["timelineSourceIndices"], [0, 1, 2, 3])
        self.assertEqual([f["present"] for f in report["sourceFrames"]], [31, 33, 35, 37])
        self.assertEqual([f["scheduleSlot"] for f in report["sourceFrames"]], [0, 1, 2, 3])
        self.assertEqual([f["qpc"] for f in report["sourceFrames"]], [11000, 13000, 15000, 17000])
        self.assertEqual([f["selectionQpc"] for f in report["sourceFrames"]], [10000, 12000, 14000, 16000])
        self.assertEqual(len(list((output / "02-add").glob("*.exr"))), 4)

    def test_auto_120hz_keeps_measured_preroll_and_immediate_first_draw(self):
        self.make_paced(ticks=(1000, 2000, 3000, 4000, 5000, 6000), slots=(0, 1, None, 2, None, 3))
        self.record.update(autoStart=True, requestPresent=12, triggerPresent=32)
        self.write_index()
        result = export(self.index, self.root / "triggered", 60, whole_cycle=True)
        self.assertEqual([f["present"] for f in result["sourceFrames"]], [31, 32, 34, 36])
        self.assertEqual(result["triggerPresent"], 32)
        self.assertEqual(result["timelineSourceIndices"], [0, 1, 2, 3])

        baseline = deepcopy(self.record)
        for change in (lambda r: r.update(triggerPresent=33), lambda r: r.update(requestPresent=31),
                       lambda r: r["frames"][0].update(coverageDraws=1),
                       lambda r: r["frames"][0].update(tileCount=1),
                       lambda r: r["frames"][1].update(coverageDraws=0, screenDraws=0, addDraws=0),
                       lambda r: r.update(autoStart=False), lambda r: r.update(autoStart="true")):
            self.record = deepcopy(baseline)
            change(self.record)
            self.write_index()
            with self.assertRaises(ValueError):
                inspect_index(self.index)

    def test_auto_fan_does_not_substitute_a_larger_later_cast(self):
        def frame(tiles, add=True):
            return dict(tileCount=tiles, coverageDraws=int(bool(tiles)), screenDraws=int(bool(tiles)), addDraws=int(add and bool(tiles)))
        frames = [frame(n) for n in (0, 1, 0, 12, 13, 0)]
        self.assertEqual(cycle_bounds(frames, first_only=True), (0, 2))
        self.assertEqual(cycle_bounds(frames), (2, 5))
        frames[1] = frame(1, False)
        with self.assertRaises(ValueError):
            cycle_bounds(frames, first_only=True)
        frames[1] = dict(tileCount=0, coverageDraws=1, screenDraws=1, addDraws=1)
        with self.assertRaises(ValueError):
            cycle_bounds(frames, first_only=True)

    def test_paced_accepts_proven_missing_grid_slot_without_synthetic_assets(self):
        self.make_paced(ticks=(1000, 5000, 6100, 7100, 8100, 9100), slots=(0, None, 2, 3, None, 4), missed=1)
        output = self.root / "gap"
        report = export(self.index, output, 60)
        self.assertEqual(report["sampleGrid"]["missedSlots"], 1)
        self.assertEqual([f["scheduleSlot"] for f in report["sourceFrames"]], [0, 2, 3, 4])
        self.assertEqual(report["timelineSourceIndices"], [0, 0, 1, 2, 3])
        self.assertEqual(report["previewGrid"]["missingScheduleSlots"], [1])
        self.assertEqual(len(list((output / "02-add").glob("*.exr"))), 4)

    def test_paced_jitter_cannot_hide_a_saved_frame(self):
        self.make_paced(ticks=(1000, 1945, 3130, 3980, 4920, 5960, 7040))
        _, legacy_map = preview_timing(self.record["frames"], self.record["qpcFrequency"], 60)
        self.assertNotIn(1, legacy_map)
        output = self.root / "jitter"
        report = export(self.index, output, 60)
        self.assertEqual(report["timelineSourceIndices"], [0, 1, 2, 3])
        self.assertFalse(report["previewGrid"]["missingScheduleSlots"])
        jsx = (output / "导入全屏蓝扇.jsx").read_text(encoding="utf-8-sig")
        config = json.loads(jsx.split("var cfg = ", 1)[1].split(";\n", 1)[0])
        self.assertEqual(config["sourceFps"], 60)
        self.assertEqual(config["timelineSourceIndices"], [0, 1, 2, 3])
        self.assertEqual(config["duration"], 4 / 60)

    def test_refresh_existing_paced_preview_preserves_media_and_backs_up_metadata(self):
        self.make_paced(ticks=(1000, 1945, 3130, 3980, 4920, 5960, 7040))
        output, backup = self.root / "refresh", self.root / "backup"
        report = export(self.index, output, 60)
        index_path = output / "sequence.json"
        report.update(previewTiming="observed_present_qpc", timelineSourceIndices=[0, 0, 2, 2, 3])
        index_path.write_text(json.dumps(report), encoding="utf-8")
        before = index_path.read_bytes()
        assets = {p: (p.stat().st_mtime_ns, hashlib.sha256(p.read_bytes()).hexdigest())
                  for p in output.glob("*/*") if p.is_file()}
        revised = refresh_paced_preview(self.index, output, backup)
        self.assertEqual(revised["timelineSourceIndices"], [0, 1, 2, 3])
        self.assertEqual(revised["previewTiming"], "native_schedule_slots")
        self.assertEqual((backup / "sequence.json").read_bytes(), before)
        self.assertEqual({p: (p.stat().st_mtime_ns, hashlib.sha256(p.read_bytes()).hexdigest())
                          for p in assets}, assets)

    def test_paced_rejects_missing_present_and_schedule_flag_mismatches(self):
        self.make_paced()
        valid = deepcopy(self.record)
        for label, corrupt in (
            ("missing Present", lambda r: r["observedPresents"].pop(1)),
            ("missed scheduled frame", lambda r: r["observedPresents"][2].update(scheduleSlot=None)),
            ("spurious selected frame", lambda r: r["observedPresents"][1].update(scheduleSlot=1)),
            ("boolean selection flag", lambda r: r["observedPresents"][2].update(scheduleSlot=True)),
            ("duplicate native frame", lambda r: r["frames"][2].update(present=r["frames"][1]["present"])),
            ("wrong selection clock", lambda r: r["frames"][2].update(selectionQpc=13999)),
            ("wrong capture clock", lambda r: r["frames"][2].update(qpc=15001)),
            ("wrong grid loss count", lambda r: r["sampleGrid"].update(missedSlots=1)),
            ("wrong cadence mode", lambda r: r.update(samplingMode="native_every_present")),
        ):
            with self.subTest(label=label):
                self.record = deepcopy(valid)
                corrupt(self.record)
                self.write_index()
                with self.assertRaises(ValueError):
                    inspect_index(self.index)

    def test_paced_whole_cycle_requires_sampled_neutral_frames_on_both_sides(self):
        self.make_paced()
        self.write_frame(0, [(3, self.edge_tile(1))])
        self.write_index()
        output = self.root / "incomplete-cycle"
        with self.assertRaisesRegex(ValueError, "No whole fan cycle"):
            export(self.index, output, 60, whole_cycle=True)
        self.assertFalse(output.exists())

    def test_paced_missing_payload_is_never_an_intentional_skip(self):
        self.make_paced()
        (self.root / self.record["frames"][1]["file"]).unlink()
        with self.assertRaisesRegex(ValueError, "Missing or mismatched frame payload"):
            inspect_index(self.index)

    def test_full_extent_neutral_and_edge_tile(self):
        emission, gain, transmission, digest = self.decode(0)
        self.assertEqual(emission.shape, (self.height, self.width, 3))
        self.assertFalse(emission.any())
        np.testing.assert_array_equal(gain, 1)
        np.testing.assert_array_equal(transmission, 1)
        raw = (self.root / self.record["frames"][0]["file"]).read_bytes()
        self.assertEqual(digest, hashlib.sha256(raw).hexdigest())

        emission, gain, transmission, _ = self.decode(2)
        self.assertEqual(np.count_nonzero(emission), 3)
        np.testing.assert_array_equal(emission[-1, -1], self.edge_tile(2)[0, 2, :3])
        self.assertEqual(np.count_nonzero(gain != 1), 2)
        np.testing.assert_array_equal(gain[-1, -1], [0.5, 1 - 2**-14, 1])
        self.assertEqual(np.count_nonzero(transmission != 1), 1)
        self.assertEqual(transmission[-1, -1], 0.75)

    def test_duplicate_and_out_of_range_tile_ids_are_rejected(self):
        for tile_ids in ([3, 3], [4]):
            with self.subTest(tile_ids=tile_ids):
                self.write_frame(2, [(tile_id, self.edge_tile(2)) for tile_id in tile_ids])
                with self.assertRaisesRegex(ValueError, "Invalid tile IDs"):
                    self.decode(2)

    def test_invalid_samples_are_rejected(self):
        for channel, value, error in (
            (0, np.nan, "Nonfinite native sample"),
            (7, 7.5, "Invalid complementary encoding"),
            (7, 16, "Invalid complementary encoding"),
            (3, 1.5, "Invalid native coverage"),
        ):
            with self.subTest(channel=channel, value=value):
                tile = self.edge_tile(2)
                tile[0, 2, channel] = value
                self.write_frame(2, [(3, tile)])
                with self.assertRaisesRegex(ValueError, error):
                    self.decode(2)

    def test_header_and_payload_corruption_are_rejected(self):
        frame_path = self.root / self.record["frames"][2]["file"]
        raw = frame_path.read_bytes()
        for payload, error in (
            (b"FANOP001" + raw[8:], "Frame header disagrees"),
            (raw[:-1], "Missing or mismatched frame payload"),
        ):
            with self.subTest(error=error):
                frame_path.write_bytes(payload)
                with self.assertRaisesRegex(ValueError, error):
                    self.decode(2)
        self.assertFalse((self.root / "failed_export").exists())
        with self.assertRaises(ValueError):
            export(self.index, self.root / "failed_export", 10)
        self.assertFalse((self.root / "failed_export").exists())

    def test_sequence_rejects_timing_and_identity_errors(self):
        frame = self.record["frames"][2]
        for key, replacement in (("present", 35), ("qpc", 1025), ("file", "../escaped.fanop"), ("bytes", 30)):
            with self.subTest(key=key):
                original = frame[key]
                frame[key] = replacement
                self.write_index()
                with self.assertRaises(ValueError):
                    inspect_index(self.index)
                frame[key] = original

    def test_offline_timelines_and_native_fp16_to_exr_roundtrip(self):
        output = self.root / "export"
        # 0.5.2-compatible layers: float32, full frame, coverage PNG.
        report = export(self.index, output, 10, precision="full", crop=False, coverage=True)
        self.assertEqual(report["timelineSourceIndices"], [0, 2, 2, 2, 3])
        self.assertEqual([frame["qpc"] for frame in report["sourceFrames"]], [1000, 1025, 1026, 1340])
        self.assertEqual(json.loads((output / "sequence.json").read_text(encoding="utf-8")), report)
        self.assertEqual(len(list((output / "01-multiply").glob("*.exr"))), 4)
        self.assertEqual(len(list((output / "02-add").glob("*.exr"))), 4)
        self.assertEqual(len(list((output / "coverage").glob("*.png"))), 4)
        for i in range(1, 5):
            expected_emission, expected_gain, expected_transmission, _ = self.decode(i - 1)
            for folder, prefix, expected in (
                ("01-multiply", "multiply", expected_gain),
                ("02-add", "add", expected_emission),
            ):
                with OpenEXR.File(str(output / folder / f"{prefix}_{i:06}.exr")) as exr:
                    pixels = exr.channels()["RGB"].pixels
                    self.assertEqual(pixels.dtype, np.float32)
                    np.testing.assert_array_equal(pixels, expected.astype(np.float32))
            with Image.open(output / "coverage" / f"coverage_{i:06}.png") as alpha:
                np.testing.assert_array_equal(np.asarray(alpha), np.rint((1 - expected_transmission) * 65535))


if __name__ == "__main__":
    unittest.main()
