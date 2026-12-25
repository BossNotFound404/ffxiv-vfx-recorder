"""S9b: fixes of the S8-S9 review: files the user owns, manifests, brightest frame."""
import json
from pathlib import Path
import sys
import unittest
from unittest import mock

import numpy as np

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
sys.path.insert(0, str(Path(__file__).resolve().parent))
import export_fan_ae as tool  # noqa: E402
import pack_fan_operations as ops  # noqa: E402
import recording_name as names  # noqa: E402
import still_export  # noqa: E402
import test_s9  # noqa: E402

FFMPEG, NAME = test_s9.FFMPEG, test_s9.NAME


class Library(unittest.TestCase):
    width, height = 32, 18
    _base = test_s9.LibraryTests
    setUp, generic, label, library, row = _base.setUp, _base.generic, _base.label, _base.library, _base.row
    write_index, edge_tile, write_frame, decode, make_paced = (
        _base.write_index, _base.edge_tile, _base.write_frame, _base.decode, _base.make_paced)

    def manifest(self):
        return json.loads((self.out / "sequence.json").read_bytes())


class UserFileTests(Library):
    def snapshot(self):
        return {p.relative_to(self.out).as_posix(): p.read_bytes() for p in self.out.rglob("*") if p.is_file()}

    @unittest.skipIf(FFMPEG is None, "ffmpeg is not installed")
    def test_an_edited_video_is_not_replaced_because_the_other_is_missing(self):
        self.library()
        multiply, add = (self.out / "03-video" / f"{NAME}_{layer}.mp4" for layer in ("multiply", "add"))
        multiply.unlink()
        add.write_bytes(add.read_bytes() + b"USER")
        before = self.snapshot()
        with self.assertRaisesRegex(FileExistsError, "H.264 双视频（不完整"):
            tool.add_formats(self.index, self.out, ["h264"])
        self.assertEqual(self.snapshot(), before)
        tool.add_formats(self.index, self.out, ["h264"], overwrite=True)
        self.assertEqual(tool.verify_export(self.out)["formatStates"]["h264"]["state"], "verified")

    def test_other_files_in_the_layer_folders_survive(self):
        self.library(formats=["exr"])
        mine = {"01-multiply/mine.exr": b"a", "01-multiply/notes.txt": b"b", "02-add/sub/deep.psd": b"c"}
        for rel, data in mine.items():
            (self.out / rel).parent.mkdir(parents=True, exist_ok=True)
            (self.out / rel).write_bytes(data)
        (self.out / "02-add" / "empty").mkdir()
        before = self.snapshot()
        with self.assertRaises(FileExistsError):
            tool.add_formats(self.index, self.out, ["exr"])
        self.assertEqual(self.snapshot(), before)
        (self.out / "01-multiply" / "multiply_000001.exr").write_bytes(b"broken")
        tool.add_formats(self.index, self.out, ["exr"], overwrite=True)
        after = self.snapshot()
        self.assertEqual({rel: after[rel] for rel in mine}, mine)
        self.assertEqual(after["01-multiply/multiply_000001.exr"], before["01-multiply/multiply_000001.exr"])
        self.assertTrue((self.out / "02-add" / "empty").is_dir())

    def test_only_foreign_files_need_no_confirmation_and_stay(self):
        self.library(formats=["exr"])
        for layer in ("01-multiply", "02-add"):
            for path in (self.out / layer).iterdir():
                path.unlink()
        (self.out / "01-multiply" / "notes.txt").write_bytes(b"mine")
        tool.add_formats(self.index, self.out, ["exr"])
        self.assertEqual((self.out / "01-multiply" / "notes.txt").read_bytes(), b"mine")
        self.assertEqual(tool.verify_export(self.out)["formatStates"]["exr"]["state"], "verified")

    def test_a_file_that_appears_during_the_export_is_not_replaced(self):
        self.library(formats=["exr"])
        for layer in ("01-multiply", "02-add"):
            for path in (self.out / layer).iterdir():
                path.unlink()
        late, real = self.out / "01-multiply" / "multiply_000001.exr", ops.export

        def export(*args, **options):
            result = real(*args, **options)
            late.write_bytes(b"late")
            return result
        with mock.patch.object(ops, "export", export), self.assertRaises(FileExistsError):
            tool.add_formats(self.index, self.out, ["exr"])
        self.assertEqual(late.read_bytes(), b"late")


class ManifestTests(Library):
    def test_a_preview_chosen_during_a_reexport_is_kept(self):
        self.library(formats=["exr"], preview=True)
        chosen, real = self.manifest()["sourceFrames"][1]["index"], ops.export

        def export(*args, **options):
            result = real(*args, **options)
            still_export.replace_preview(self.index, chosen, self.out)
            return result
        with mock.patch.object(ops, "export", export):
            tool.add_formats(self.index, self.out, ["exr"], overwrite=True)
        report = self.manifest()
        self.assertEqual((report["preview"]["frame"], report["preview"]["chosen"], len(report["reexports"])), (chosen, True, 1))

    def test_a_failed_manifest_write_keeps_the_old_preview(self):
        self.library(formats=["exr"], preview=True)
        picture, manifest = self.out / f"{NAME}_预览.png", (self.out / "sequence.json").read_bytes()
        before = picture.read_bytes()
        frame = self.manifest()["sourceFrames"][1]["index"]
        with mock.patch.object(ops, "write_manifest", side_effect=OSError("full")), self.assertRaises(OSError):
            still_export.replace_preview(self.index, frame, self.out, "light")
        self.assertEqual((picture.read_bytes(), (self.out / "sequence.json").read_bytes()), (before, manifest))
        self.assertFalse(list(self.out.glob("*.partial")))

    def test_the_guide_fits_any_chosen_frame(self):
        self.library(formats=["exr"], preview=True)
        guide = (self.out / "导入说明.txt").read_text(encoding="utf-8-sig")
        self.assertIn("预览图", guide)
        self.assertNotIn("最亮", guide)

    def test_a_manifest_that_is_not_an_object_does_not_stop_the_scan(self):
        self.library(formats=["exr"])
        other = self.out.parent / "另一条"
        other.mkdir()
        (other / "sequence.json").write_text("[]", encoding="utf-8")
        self.assertEqual(self.row()["name"], NAME)

    def test_the_index_is_found_by_content_when_names_repeat(self):
        report = self.library(formats=["exr"])
        near = self.root / names.LIBRARY / self.index.name
        near.write_text("{}", encoding="utf-8")
        self.assertEqual(names.find_index(self.out, report), self.index)
        with self.assertRaisesRegex(ValueError, "不符"):
            still_export.export_still(near, 0, self.out)
        near.unlink()
        Path(str(near) + ".raw-deleted.json").write_text(json.dumps({"indexSha256": "0" * 64}), encoding="utf-8")
        self.assertEqual(names.find_index(self.out, report), self.index)


class BrightestTests(Library):
    def test_it_is_searched_only_for_a_preview(self):
        self.assertNotIn("brightestFrame", self.library(formats=["exr"]))

    def test_a_failure_costs_the_preview_only(self):
        with mock.patch.object(ops.np, "einsum", side_effect=MemoryError()):
            report = self.library(formats=["exr"], preview=True)
        self.assertIn("MemoryError", report["previewSkipped"])
        self.assertNotIn("preview", report)
        self.assertEqual(tool.verify_export(self.out)["formatStates"]["exr"]["state"], "verified")

    def test_a_failed_guide_leaves_no_half_preview(self):
        real, calls = ops.preview_files, []

        def preview_files(report, *rest):
            calls.append(1)
            if report.get("preview"):
                raise OSError("guide")
            return real(report, *rest)
        with mock.patch.object(ops, "preview_files", preview_files):
            report = self.library(formats=["exr"], preview=True)
        self.assertNotIn("preview", report)
        self.assertIn("guide", report["previewSkipped"])
        self.assertFalse(list(self.out.glob("*预览.png")))

    def pick(self, *frames):
        stored = {f"f{i}": data for i, data in enumerate(frames)}
        search = ops.BrightestFrame(Path("."), 2, 2)
        with mock.patch.object(ops, "decode_frame", lambda path, *_: (*stored[path.name], "sha")):
            for i, data in enumerate(frames):
                search.add({"index": i, "file": f"f{i}"}, *data)
        return search.index

    def test_ties_go_to_the_larger_area_like_the_review(self):
        dark, one = np.zeros((2, 2, 3)), np.ones((2, 2))
        gain = np.ones((2, 2, 3))
        light = dark.copy()
        light[0, 0] = 1
        wide = gain.copy()
        wide[:] = 0.5
        half = one.copy()
        half[0] = 0.5
        self.assertEqual(self.pick((light, gain, one), (light, wide, one), (light, gain, one)), 1)
        self.assertEqual(self.pick((dark, gain, half), (dark, wide, one), (dark, gain, one)), 1)
        self.assertEqual(self.pick((dark, wide, one), (light, gain, one)), 1)
        self.assertEqual(self.pick((light, gain, one), (light, gain, one)), 0)
        self.assertIsNone(self.pick((dark, gain, one)))


del Library   # only a base: unittest would collect it as an empty case


if __name__ == "__main__":
    unittest.main()
