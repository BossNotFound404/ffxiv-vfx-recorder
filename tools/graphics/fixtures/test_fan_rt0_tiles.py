"""Offline format, witness staging and full AE export regressions."""

import json
from pathlib import Path
import struct
from tempfile import TemporaryDirectory
from types import SimpleNamespace
import unittest
from unittest.mock import patch

import numpy as np

from export_fan_ae import export
from pack_terrain_fan import ADD, ASSET, ASSET_SHA256, BLENDS, COVERAGE, SCREEN
from replay_alpha_witness import METHOD
from rt0_tile_bundle import FILE_KEYS, open_rt0_tiles, read_rt0_bytes, valid_extent


def stored_record(sequence, side, width, height, mode, data):
    return struct.pack("<6I", sequence, side, width, height, mode, len(data)) + data


def bundled(*records):
    return struct.pack("<8sI", b"FANRT001", len(records)) + b"".join(records)


def capture_pair(report, sequence, width, height):
    return {"width": width, "height": height, "rowBytes": width * 8, "layout": "rgba16f",
            **{key: f"{report.name}.draw-{sequence}.{side}.rgba16f"
               for key, side in zip(FILE_KEYS, ("before", "after"))}}


def write_json(path, value):
    path.write_text(json.dumps(value), encoding="utf-8")


class BundleTests(unittest.TestCase):
    def test_full_target_requires_the_actual_render_extent(self):
        full = {"width": 2560, "height": 1440, "x": 0, "y": 0, "targetWidth": 2560, "targetHeight": 1440}
        self.assertTrue(valid_extent(full, "full_target"))
        self.assertFalse(valid_extent(full, "center_crop"))
        self.assertFalse(valid_extent(dict(full, width=512, height=512, x=1024, y=464), "full_target"))
        self.assertFalse(valid_extent(dict(full, height=1441, targetHeight=1441), "full_target"))

    def setUp(self):
        work = TemporaryDirectory()
        self.addCleanup(work.cleanup)
        self.report = Path(work.name) / "native.json.frame-0.json"
        self.path = self.report.with_suffix(".rt0tiles")
        self.width, self.height = 35, 33
        self.cap = capture_pair(self.report, 7, self.width, self.height)
        self.cap2 = capture_pair(self.report, 12, 4, 8)
        self.events = [{"sequence": 7, "pixelCapture": self.cap}, {"sequence": 12, "pixelCapture": self.cap2}]
        self.record = {"rt0TileBundle": self.path.name, "events": self.events}
        self.base = bytes(self.width * self.height * 8)
        self.edge = bytes(range(1, 25))  # Bottom-right tile is three pixels by one row.
        self.delta = struct.pack("<II", 1, 3) + self.edge
        self.after = self.base[:-24] + self.edge
        self.other = bytes(range(256))
        self.planes = [
            stored_record(7, 0, self.width, self.height, 0, self.base),
            stored_record(7, 1, self.width, self.height, 1, self.delta),
            stored_record(12, 0, 4, 8, 0, self.other),
            stored_record(12, 1, 4, 8, 1, struct.pack("<I", 0)),
        ]

    def read(self, record):
        with open_rt0_tiles(self.report, record) as tiles:
            return [read_rt0_bytes(self.report.parent, event["pixelCapture"], key, tiles)
                    for event in record["events"] for key in FILE_KEYS]

    def test_partial_edge_shape_reset_unchanged_and_legacy_parity(self):
        self.path.write_bytes(bundled(*self.planes))
        planes = self.read(self.record)
        self.assertEqual([raw for _, raw in planes], [self.base, self.after, self.other, self.other])
        for name, raw in planes:
            (self.report.parent / name).write_bytes(raw)
        self.assertEqual(self.read({"events": self.events}), planes)

    def test_partial_width_tile_restarts_each_row_at_the_plane_stride(self):
        rows = [bytes([i + 1]) * 24 for i in range(32)]
        payload = struct.pack("<II", 2, 1) + b"".join(rows) + struct.pack("<I", 3) + self.edge
        plane = stored_record(7, 1, self.width, self.height, 1, payload)
        self.path.write_bytes(bundled(self.planes[0], plane, *self.planes[2:]))
        self.assertEqual(self.read(self.record)[1][1], b"".join(bytes(32 * 8) + row for row in [*rows, self.edge]))

    def test_reject_header_plane_identity_and_shape(self):
        original = bundled(*self.planes)
        for offset, replacement in ((0, b"BADMAGIC"), (8, struct.pack("<I", 3)),
                                    (12, struct.pack("<I", 8)), (16, struct.pack("<I", 1)),
                                    (20, struct.pack("<I", 34)), (24, struct.pack("<I", 512)),
                                    (28, struct.pack("<I", 1)), (28, struct.pack("<I", 4)),
                                    (32, struct.pack("<I", 0xFFFFFFFF))):
            with self.subTest(offset=offset, replacement=replacement):
                self.path.write_bytes(original[:offset] + replacement + original[offset + len(replacement):])
                with self.assertRaises(ValueError):
                    self.read(self.record)
        with self.subTest("delta after geometry change"):
            without_anchor = stored_record(12, 0, 4, 8, 1, struct.pack("<I", 0))
            self.path.write_bytes(bundled(*self.planes[:2], without_anchor, self.planes[-1]))
            with self.assertRaisesRegex(ValueError, "same dimensions"):
                self.read(self.record)

    def test_reject_invalid_tile_count_indexes_payload_sizes_and_trailing_bytes(self):
        cases = (struct.pack("<I", 5), struct.pack("<II", 1, 4), struct.pack("<I", 1),
                 self.delta[:-1], self.delta + b"a",
                 struct.pack("<II", 2, 3) + self.edge + struct.pack("<I", 3) + self.edge,
                 struct.pack("<II", 2, 3) + self.edge + struct.pack("<I", 1) + bytes(3 * 32 * 8))
        for i, delta in enumerate(cases):
            with self.subTest(case=i):
                plane = stored_record(7, 1, self.width, self.height, 1, delta)
                self.path.write_bytes(bundled(self.planes[0], plane, *self.planes[2:]))
                with self.assertRaises(ValueError):
                    self.read(self.record)
        for raw in (bundled(*self.planes)[:-1], bundled(*self.planes) + b"a"):
            self.path.write_bytes(raw)
            with self.assertRaises(ValueError):
                with open_rt0_tiles(self.report, self.record) as tiles:
                    tiles.read(self.cap["beforeFile"])

    def test_reject_unsafe_storage_or_logical_filenames_and_unsorted_report(self):
        raw = bundled(*self.planes)
        self.path.write_bytes(raw)
        for name in (None, "../" + self.path.name, "other.rt0tiles", "nested/" + self.path.name):
            with self.subTest(name=name), self.assertRaisesRegex(ValueError, "own sidecar"):
                self.read({**self.record, "rt0TileBundle": name})
        with self.assertRaisesRegex(ValueError, "ordinal"):
            self.read({**self.record, "events": self.events[::-1]})
        self.cap["afterFile"] = self.cap["beforeFile"]
        with self.assertRaisesRegex(ValueError, "logical filename"):
            self.read(self.record)


def make_sequence(folder, compact):
    folder.mkdir()
    index = folder / "native.json"
    width = height = 128
    y, x = np.indices((height, width))
    base = np.ones((height, width, 4), "<f2")
    base[..., :3] = np.stack((.12 + x / 660 + y / 510,
                               .17 + x / 530 + y / 620, .07 + x / 730 + y / 490), axis=-1)
    base.view("<u2")[0, :2, 0] = [0x8000, 0x0001]  # Signed zero and a subnormal.
    effect = (slice(64, 68), slice(64, 68))
    terminal = np.full(base.shape, 255, np.uint8)
    terminal[..., :3] = np.rint(base[..., :3].astype(np.float64) * [280, 250, 300] + [12, 15, 19])
    crop = {"x": 0, "y": 0, "width": width, "height": height, "targetWidth": width, "targetHeight": height}
    common = {"hostExecutable": "ffxiv_dx11.exe", "processId": 123, "sessionShot": 1}
    roles = [(COVERAGE, [3]), (ADD, [9]), (SCREEN, [4, 5, 6, 7, 8])]
    frames = []
    raw_bytes = witness_bytes = 0
    for i, phase in enumerate("NNNNNBBNNNNN"):
        report = folder / f"{index.name}.frame-{i}.json"
        timing = {"index": i, "qpc": 1000 + 50 * i}
        frame = {**timing, "present": 401 + i, "report": report.name}
        frames.append(frame)
        events, records = [], []
        terminal_file = report.name + ".swapchain.rgba8"
        written_terminal = terminal.copy()
        if phase == "B":
            written_terminal[effect] = [90, 30, 150, 255]
        (folder / terminal_file).write_bytes(written_terminal.tobytes())
        previous = base
        for sequence, (role, definitions) in enumerate(roles if phase == "B" else (), 1):
            cap = {**capture_pair(report, sequence, width, height), **crop, "status": "captured",
                   "forwarded": True, "rtIndex": 0, "viewFormat": 10, "resourceFormat": 10,
                   "sampleCount": 1, "srgb": False, "captureRule": role, "stage": "draw_rt0_before_after",
                   "targetResourceId": 1, "targetViewId": 2, "mipSlice": 0, "arraySlice": 0}
            _, src, dst, texture = BLENDS[role]
            events.append({"sequence": sequence, "pixelCapture": cap, "blendEnabled": True, "blendOp": 1,
                           "writeMask": 15, "srcBlend": src, "dstBlend": dst, "srcAlphaBlend": 1,
                           "dstAlphaBlend": 6, "alphaBlendOp": 1, "fanTextures": [{"name": texture}],
                           "fanCandidate": {"role": role, "expectedBlendAndTarget": True,
                                            "authoredParticleDefinitions": definitions}})
            after = previous.copy()
            if role == COVERAGE:
                after[effect] = previous[effect] * .75
                after[effect][..., 2] += .03125
                filename = f"{report.name}.draw-{sequence}.packet"
                packet = b"synthetic coverage witness"
                (folder / filename).write_bytes(packet)
                witness_bytes += len(packet)
                cap["alphaWitness"] = {"status": "captured", "method": METHOD, "file": filename, "bytes": len(packet)}
            if role == ADD:
                after[effect][..., 2] += .0625
            if role == SCREEN:
                after[effect][..., 0] += (1 - previous[effect][..., 0]) * .125
            if compact:
                before_payload = previous.tobytes() if sequence == 1 else struct.pack("<I", 0)
                records.append(stored_record(sequence, 0, width, height, int(sequence != 1), before_payload))
                changed_tile = struct.pack("<II", 1, 10) + after[64:96, 64:96].tobytes()
                records.append(stored_record(sequence, 1, width, height, 1, changed_tile))
            else:
                for key, plane in zip(FILE_KEYS, (previous, after)):
                    (folder / cap[key]).write_bytes(plane.tobytes())
            previous = after
        n = int(phase == "B")
        raw_bytes += width * height * (4 + 16 * len(events))
        record = {**common, "api": "D3D11", "captureMode": "manual", "pixelCaptureMode": "before_after_rt0",
                  "width": width, "height": height, "present": frame["present"],
                  "sequenceFrame": {**timing, "qpcFrequency": 1000}, "sampledPresentThreadId": 1,
                  "armPresentThreadId": 1, "deferredDrawsObserved": 0, "drawCount": len(events),
                  "drawIndexedCount": 0, "events": events,
                  "fanCast": {"asset": ASSET, "assetSha256": ASSET_SHA256, "status": "captured",
                              "qualification": "captured", "rejectedAnchorDraws": 0, "budgetDroppedDraws": 0,
                              "observationEntriesDropped": 0, "textureMatchedDraws": len(events),
                              "stagedCoverageDraws": n, "stagedDecalAddDraws": n, "stagedLightningDraws": n},
                  "terminalColor": {**crop, "status": "captured", "viewFormat": 28, "resourceFormat": 28,
                                    "formatSource": "swapchain_resource_desc", "layout": "rgba8", "sampleCount": 1,
                                    "rowBytes": width * 4, "mipSlice": 0, "arraySlice": 0, "targetResourceId": 3,
                                    "readbackThreadId": 1, "file": terminal_file,
                                    "stage": "swapchain_before_reshade_and_dxgi_present"}}
        if records:
            bundle = report.with_suffix(".rt0tiles")
            bundle.write_bytes(bundled(*records))
            record["rt0TileBundle"] = bundle.name
        write_json(report, record)
    write_json(index, {**common, "schema": "fan-native-sequence-v1", "status": "complete", "asset": ASSET,
                       "assetSha256": ASSET_SHA256, "armQpc": 950, "armPresent": 400, "qpcFrequency": 1000,
                       "observedFrames": len(frames), "requestedFrames": len(frames), "frames": frames,
                       "stagedPixelBytes": raw_bytes, "pixelByteBudget": raw_bytes,
                       "stagedWitnessPacketBytes": witness_bytes, "witnessPacketByteBudget": witness_bytes})
    return index


class ExportBundleTests(unittest.TestCase):
    def test_export_raw_and_compact_with_same_output_and_witness_inputs(self):
        with TemporaryDirectory() as work:
            folder = Path(work)
            raw, compact = make_sequence(folder / "raw", False), make_sequence(folder / "compact", True)
            index_bytes = compact.read_bytes()
            self.assertEqual(raw.read_bytes(), index_bytes)
            exe = folder / "replay.exe"
            exe.write_bytes(b"test double")
            raw_input_pairs = []

            def mock_replayer(argv, **kwargs):
                _, mode, _packet, before, after, out = argv
                self.assertEqual(mode, "--coverage-controls")
                before, after = Path(before).read_bytes(), Path(after).read_bytes()
                raw_input_pairs.append((before, after))
                self.assertEqual(struct.unpack_from("<H", before)[0], 0x8000)
                self.assertEqual(struct.unpack_from("<H", before, 8)[0], 0x0001)
                rgba = np.frombuffer(after, "<f2").reshape(128, 128, 4)
                black = np.zeros_like(rgba)
                black[..., 3] = rgba[..., 3]
                black[64:68, 64:68, 2] = .03125
                out = Path(out)
                out.mkdir()
                write_json(out / "result.json", {"status": "baseline_exact", "method": METHOD, "sequence": 1,
                                                  "width": 128, "height": 128, "x": 0, "y": 0,
                                                  "targetWidth": 128, "targetHeight": 128, "seedAlpha": 1,
                                                  "nativeAfterComparedBytes": 128 * 128 * 8,
                                                  "witnessRgbComparedBytes": 128 * 128 * 6, "backgroundAlpha": 1,
                                                  "stage": "single_coverage_draw_rt0_linear",
                                                  "controls": ["black", "white", "gray", "green", "pattern"]})
                (out / "transmission.r16f").write_bytes(rgba[..., 3].tobytes())
                (out / "black.rgba16f").write_bytes(black.tobytes())
                return SimpleNamespace(returncode=0, stderr="")

            with patch("replay_alpha_witness.subprocess.run", side_effect=mock_replayer):
                left = export(raw, folder / "raw-ae", exe)
                right = export(compact, folder / "compact-ae", exe)
            self.assertEqual(len(raw_input_pairs), 4)
            self.assertEqual(raw_input_pairs[:2], raw_input_pairs[2:])
            self.assertEqual(compact.read_bytes(), index_bytes)
            self.assertFalse(list(compact.parent.glob("*.rgba16f")))
            for key in ("autoSelection", "nativeIndexSha256", "aeCleanPlate", "timing", "portableColor"):
                self.assertEqual(left[key], right[key])
            self.assertEqual(len(left["frames"]), len(right["frames"]))
            for old, new in zip(left["frames"], right["frames"]):
                for key in ("outputSha256", "coverageAlpha", "stages", "interstageGaps"):
                    self.assertEqual(old[key], new[key])
                hashes = {name: sha for name, sha in new["inputSha256"].items() if name.endswith(".rgba16f")}
                self.assertEqual(hashes, {name: old["inputSha256"][name] for name in hashes})
            self.assertTrue(any(name.endswith(".rt0tiles") for name in right["displayProfile"]["evidenceSha256"]))
            self.assertEqual((folder / "raw-ae/clean-plate.png").read_bytes(),
                             (folder / "compact-ae/clean-plate.png").read_bytes())


if __name__ == "__main__":
    unittest.main()
