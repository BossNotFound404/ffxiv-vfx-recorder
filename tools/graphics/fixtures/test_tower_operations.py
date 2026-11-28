"""Regressions for the native m0119 protocol and cropped linear operation passes."""

from copy import deepcopy
import hashlib
import json
from pathlib import Path
import shutil
import struct
import subprocess
from tempfile import TemporaryDirectory
import unittest

import numpy as np
import OpenEXR
from PIL import Image

from operation_review import review
from pack_fan_operations import HEADER
from pack_tower_operations import (ASSET, ASSET_SHA256, IDENTIFICATION, IMPORTER, NATIVE_SCHEMA, ROLE_MASKS,
                                   export, inspect_index)
from pack_terrain_fan import ASSET as FAN_ASSET, ASSET_SHA256 as FAN_SHA


class TowerOperationTests(unittest.TestCase):
    width, height = 19, 17

    def setUp(self):
        temporary = TemporaryDirectory()
        self.addCleanup(temporary.cleanup)
        self.root = Path(temporary.name)
        self.index = self.root / "draws-tower.json"
        freq, arm = 120000, 10000
        ticks = (1000, 5000, 6100, 7100, 8100, 9100)
        slots = (0, None, 2, 3, None, 4)
        ledger = [{"present": 31 + i, "qpc": arm + tick, "scheduleSlot": slot}
                  for i, (tick, slot) in enumerate(zip(ticks, slots))]
        self.record = {
            "schema": NATIVE_SCHEMA, "asset": ASSET, "assetSha256": ASSET_SHA256,
            "captureExtent": "full_target", "assetIdentification": IDENTIFICATION,
            "status": "complete", "samplingMode": "paced_qpc", "hostExecutable": "fixture.exe",
            "requestedFrames": 4, "observedFrames": 4, "qpcFrequency": freq, "armQpc": arm, "armPresent": 30,
            "fullTargetWidth": self.width, "fullTargetHeight": self.height,
            "sampleGrid": {"originQpc": arm, "rate": 60, "earlyToleranceQpcTicks": 120,
                           "missedSlots": 1, "maxObservedPresents": 192, "maxElapsedQpcTicks": 16 * freq},
            "observedGamePresents": len(ledger), "observedPresents": ledger, "faultPresent": 0,
            "towerFaultMatchedMask": 0, "towerFaultMissingMask": 0, "towerFaultDrawOrdinal": 0,
            "towerGroupFrames": 2, "towerPartialGroupFrames": 1,
            "towerGroupQualification": "complete_and_provisional_partial_groups", "frames": [],
        }
        previous, masks = arm, iter((0, 0x24, 255, 255))
        for row in ledger:
            if row["scheduleSlot"] is not None:
                i = len(self.record["frames"])
                mask = next(masks)
                frame = {**row, "index": i, "selectionQpc": previous, "file": f"{self.index.name}.frame-{i}.fanop",
                         "towerDrawMask": mask, "towerMissingMask": 255 ^ mask if mask else 0,
                         **{role: (mask & bits).bit_count() for role, bits in ROLE_MASKS.items()}}
                self.record["frames"].append(frame)
                self.write_payload(i, [] if i == 0 else [self.edge_tile(i)])
            previous = row["qpc"]
        self.write_index()

    def edge_tile(self, i):
        tile = np.zeros((16, 16, 8), dtype="<f2")
        tile[..., 7] = 15
        if i == 2:
            tile[15, 1] = [0, 1.25, 0, 0, 0, 0.125, 0, 15]
            return 1, tile
        tile[0, 2] = [i, 0, 0, 0.25, 0.5, 0, 0, 15]
        tile[1, 2, 0] = 77  # a padded pixel outside this odd-height viewport
        return 3, tile

    def write_payload(self, i, tiles):
        frame = self.record["frames"][i]
        raw = HEADER.pack(b"FANOP002", self.record["fullTargetWidth"], self.record["fullTargetHeight"],
                          16, len(tiles), i, frame["present"])
        raw += b"".join(struct.pack("<I", tile_id) + tile.tobytes() for tile_id, tile in tiles)
        frame.update(tileCount=len(tiles), bytes=len(raw))
        (self.root / frame["file"]).write_bytes(raw)

    def write_index(self):
        self.index.write_text(json.dumps(self.record), encoding="utf-8")

    def test_odd_edge_crop_preserves_native_values_and_timing(self):
        output = self.root / "capture"
        result = export(self.index, output, padding=1, intro=(0, 1), sustain=(2, 3))
        self.assertEqual((result["width"], result["height"]), (19, 17))
        self.assertEqual(result["supportBoundsXYXYExclusive"], [17, 15, 19, 17])
        self.assertEqual(result["crop"], {"x": 16, "y": 14, "width": 3, "height": 3})
        self.assertEqual(result["cropPlacement"], {"centerX": 17.5, "centerY": 15.5, "scale": [100, 100]})
        self.assertEqual(result["durationSeconds"], 5 / 60)
        self.assertEqual(result["importer"], IMPORTER)
        self.assertTrue((output / IMPORTER).is_file())
        self.assertEqual(result["timelineSourceIndices"], [0, 0, 1, 2, 3])
        self.assertEqual(result["previewGrid"]["missingScheduleSlots"], [1])
        self.assertEqual(result["phaseRanges"]["intro"]["timelineRangeInclusive"], [0, 2])
        self.assertEqual(result["phaseRanges"]["sustain"]["timelineRangeInclusive"], [3, 4])
        self.assertEqual([f["towerDrawMask"] for f in result["sourceFrames"]], [0, 36, 255, 255])
        self.assertEqual([f["peakLinearEmission"] for f in result["sourceFrames"]], [0, 1, 1.25, 3])
        self.assertEqual(result["nativeIndexSha256"], hashlib.sha256(self.index.read_bytes()).hexdigest())
        self.assertEqual(len(list((output / "02-add").glob("*.exr"))), 4)
        for name, expected in (("01-multiply/multiply_000002.exr", [0.5, 1, 1]),
                               ("02-add/add_000002.exr", [1, 0, 0])):
            with OpenEXR.File(str(output / name)) as image:
                values = image.channels()["RGB"].pixels
                self.assertEqual(values.shape, (3, 3, 3))
                np.testing.assert_equal(values[2, 2], expected)
        with Image.open(output / "coverage/coverage_000002.png") as image:
            self.assertEqual(np.asarray(image)[2, 2], 16384)

    def test_explicit_slice_preserves_ids_and_full_canvas_option(self):
        result = export(self.index, self.root / "slice", first=1, last=3, sustain=(2, 3), full_canvas=True)
        self.assertEqual(result["sourceRangeInclusive"], [1, 3])
        self.assertEqual([f["index"] for f in result["sourceFrames"]], [1, 2, 3])
        self.assertEqual(result["timelineSourceIndices"], [0, 1, 2])
        self.assertEqual(result["crop"], dict(x=0, y=0, width=19, height=17))
        self.assertEqual(result["phaseRanges"]["sustain"]["mediaRangeInclusive"], [1, 2])
        self.assertEqual(result["previewGrid"]["missingScheduleSlots"], [])
        with self.assertRaisesRegex(ValueError, "intro range"):
            export(self.index, self.root / "invalid-clip", first=1, intro=(0, 1))

    def test_manual_short_stop_review_and_reviewed_trim(self):
        self.record.update(manualStopMode=True, requestedFrames=120, requestedFrameCount=120, observedFrames=4,
                           frameCount=4, matchedTarget=True, stopReason="user", missingRequestedFrames=0)
        self.record["sampleGrid"].update(maxObservedPresents=16 * 120 + 128, maxElapsedQpcTicks=17 * 120000)
        self.write_index()
        path = self.root / "review.json"
        plan = review(self.index, path, inspect_index, fan=False)
        self.assertEqual((plan["sourceCount"], plan["firstActive"], plan["lastActive"]), (4, 1, 3))
        self.assertEqual(plan["brightest"], 2)
        self.assertEqual([r["seconds"] for r in plan["frames"]], [0, 2 / 60, 3 / 60, 4 / 60])
        self.assertEqual(plan["durationSeconds"], 5 / 60)
        report = export(self.index, self.root / "trim", first=1, last=1, approved_review=path)
        self.assertEqual(report["selectedGroupQualification"], "provisional_partial_groups_only")
        self.assertEqual(report["sourceFrames"][0]["sha256"], plan["frames"][1]["sha256"])
        with self.assertRaisesRegex(ValueError, "没有可见"):
            export(self.index, self.root / "blank-slice", first=0, last=0)
        self.write_payload(1, [self.edge_tile(3)])
        with self.assertRaisesRegex(ValueError, "预览不一致"):
            export(self.index, self.root / "stale", first=1, approved_review=path)
        self.assertFalse((self.root / "stale").exists())

    @unittest.skipUnless(shutil.which("node"), "Node.js is required for the AE scripting mock")
    def test_ae_import_held_slots_and_single_image_slice(self):
        runner = Path(__file__).with_name("test_tower_ae_import.cjs")
        for label, options in (("含缺帧", {}), ("单张", {"first": 2, "last": 2})):
            with self.subTest(label=label):
                output = self.root / label
                export(self.index, output, padding=1, **options)
                subprocess.run(["node", str(runner), str(output)], check=True)

    def test_cross_asset_and_unverified_status_rejected(self):
        valid = deepcopy(self.record)
        for change in (dict(asset=FAN_ASSET, assetSha256=FAN_SHA),
                       dict(asset="vfx/omen/eff/m0562_share_trap_o0g2.avfx"),
                       dict(status="operation_tower_multiple_or_duplicate_groups", faultPresent=53)):
            with self.subTest(change=change):
                self.record = {**valid, **change}
                self.write_index()
                with self.assertRaises(ValueError):
                    inspect_index(self.index)

    def test_partial_qualification_and_counts_are_validated(self):
        self.assertEqual(inspect_index(self.index)[0]["towerPartialGroupFrames"], 1)
        valid = deepcopy(self.record)
        for change in (dict(towerMissingMask=0), dict(coverageDraws=2), dict(towerDrawMask=0)):
            with self.subTest(change=change):
                self.record = deepcopy(valid)
                self.record["frames"][1].update(change)
                self.write_index()
                with self.assertRaises(ValueError):
                    inspect_index(self.index)
        self.record = deepcopy(valid)
        self.record["towerGroupQualification"] = "complete_groups_only"
        self.write_index()
        with self.assertRaisesRegex(ValueError, "qualification"):
            inspect_index(self.index)

    def test_identity_guard_applies_outside_the_requested_range(self):
        path = self.root / self.record["frames"][0]["file"]
        before = path.read_bytes()
        broken = bytearray(before)
        struct.pack_into("<I", broken, HEADER.size - 4, 99)
        path.write_bytes(broken)
        with self.assertRaisesRegex(ValueError, "source frame 0"):
            export(self.index, self.root / "invalid", first=1)
        self.assertFalse((self.root / "invalid").exists())

    def test_accepts_measured_2576_by_1479(self):
        self.record.update(fullTargetWidth=2576, fullTargetHeight=1479)
        for i in range(4):
            self.write_payload(i, [])
        self.write_index()
        self.assertEqual(inspect_index(self.index)[0]["fullTargetHeight"], 1479)
        self.record["fullTargetHeight"] = 2000
        self.write_index()
        with self.assertRaisesRegex(ValueError, "pixel count"):
            inspect_index(self.index)


if __name__ == "__main__":
    unittest.main()
