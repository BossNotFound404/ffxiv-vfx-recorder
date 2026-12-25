"""S9: recording names, the export library and the preview picture."""
import hashlib
import json
from pathlib import Path
import shutil
import subprocess
import sys
import unittest
from unittest import mock

import numpy as np
from PIL import Image

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
sys.path.insert(0, str(Path(__file__).resolve().parent))
import export_fan_ae as tool  # noqa: E402
import operation_review  # noqa: E402
from pack_fan_operations import inspect_index  # noqa: E402
import raw_pack  # noqa: E402
import recording_name as names  # noqa: E402
import still_export  # noqa: E402
import test_fan_operations  # noqa: E402
import test_video_07  # noqa: E402

BASE, GENERIC, FFMPEG = test_fan_operations.FanOperationTests, test_video_07.Release07Tests, test_video_07.FFMPEG
NAME = "绝命战士-蓝扇形_20261216-0029"


class NameTests(unittest.TestCase):
    def test_only_plain_single_names(self):
        for good in (NAME, "a", "塔 (2)", "50％", "🔥_1"):
            self.assertTrue(names.valid_name(good), good)
        for bad in ("", " a", "a.", "a/b", "a\\b", "..", "50%", "a\nb", "a b", "x" * 81, None, 3):
            self.assertFalse(names.valid_name(bad), repr(bad))


class LibraryTests(unittest.TestCase):
    width, height = 32, 18
    setUp = BASE.setUp
    write_index, edge_tile, write_frame, decode, make_paced = (
        BASE.write_index, BASE.edge_tile, BASE.write_frame, BASE.decode, BASE.make_paced)
    generic = GENERIC.generic

    def label(self, **change):
        value = {"schema": names.LABEL_SCHEMA, "name": NAME, "requestToken": "fixture-07", "recordedAt": "2026-12-16T00:29:00+09:00",
                 "preset": {"path": "vfx/a.avfx", "name": "绝命战士-蓝扇形", "group": "绝伊甸"}, **change}
        names.label_path(self.index).write_text(json.dumps(value), encoding="utf-8")

    def library(self, **options):
        self.generic()
        self.label()
        self.out = self.root / names.LIBRARY / "绝伊甸" / NAME
        options.setdefault("formats", ["h264"] if FFMPEG else ["exr"])
        return tool.export_paced(self.index, self.out, **options)

    def row(self):
        rows = tool.scan_exports(self.root)["exports"]
        self.assertEqual(len(rows), 1, rows)
        return rows[0]

    @unittest.skipIf(FFMPEG is None, "ffmpeg is not installed")
    def test_named_export_is_complete_listed_and_reexported(self):
        report = self.library(preview=True)
        video = [self.out / "03-video" / f"{NAME}_{layer}.mp4" for layer in ("multiply", "add")]
        self.assertTrue(all(p.is_file() for p in video))
        self.assertEqual((report["mediaName"], report["label"]["preset"]["group"]), (NAME, "绝伊甸"))
        importer = (self.out / tool.GENERIC_IMPORTER).read_text(encoding="utf-8-sig")
        self.assertIn(f"03-video/{NAME}_add.mp4", importer)
        self.assertIn(f'"name": "{NAME}"', importer)
        self.assertIn("预览", (self.out / "导入说明.txt").read_text(encoding="utf-8-sig"))
        row = self.row()
        self.assertEqual((row["name"], row["formats"], row["raw"]), (NAME, ["h264"], "raw"))
        self.assertEqual(Path(row["index"]), self.index)
        self.assertEqual(tool.verify_export(self.out)["formatStates"]["h264"]["state"], "verified")

        preview = (self.out / report["preview"]["file"]).read_bytes()
        summary = tool.add_formats(self.index, self.out, ["exr", "h264"], overwrite=True)
        self.assertEqual(summary["formats"], ["exr", "h264"])
        after = json.loads((self.out / "sequence.json").read_bytes())
        self.assertEqual((after["mediaName"], after["preview"], after["label"]),
                         (NAME, report["preview"], report["label"]))
        self.assertEqual((self.out / report["preview"]["file"]).read_bytes(), preview)
        self.assertFalse((self.out / "03-video" / "multiply.mp4").exists())
        states = tool.verify_export(self.out)["formatStates"]
        self.assertEqual([states[f]["state"] for f in ("exr", "h264")], ["verified", "verified"])
        video[0].unlink()
        self.assertEqual(self.row()["formatStates"]["h264"]["state"], "damaged")

    def test_renamed_folders_still_find_their_raw_data(self):
        self.library()
        group = self.out.parent.rename(self.out.parent.with_name("改过名的分组"))
        (group / NAME).rename(group / "改过名的素材")
        row = self.row()
        self.assertEqual((row["name"], row["raw"], Path(row["index"])), ("改过名的素材", "raw", self.index))
        raw_pack.pack(self.index)
        self.assertEqual(self.row()["raw"], "packed")
        raw_pack.delete_raw(self.index)
        self.assertEqual(self.row()["raw"], "deleted")

    def test_interrupted_reexport_in_the_library_is_listed(self):
        self.library()
        backup = self.out.parent / f"{tool.BACKUP_PREFIX}{NAME}-x-1"
        backup.mkdir()
        (backup / "journal.json").write_text(json.dumps({"folder": NAME, "state": "replacing"}), encoding="utf-8")
        self.assertEqual(self.row()["interrupted"], str(backup))

    def test_old_layout_keeps_its_names_beside_the_library(self):
        self.generic()
        old = self.root / "x-generic-AE"
        report = tool.export_paced(self.index, old, formats=["h264"] if FFMPEG else ["exr"])
        self.assertNotIn("mediaName", report)
        if FFMPEG:
            self.assertTrue((old / "03-video" / "multiply.mp4").is_file())
        self.label()
        tool.export_paced(self.index, self.root / names.LIBRARY / NAME, formats=["exr"])   # directly in the library
        self.assertEqual({r["name"] for r in tool.scan_exports(self.root)["exports"]}, {"x-generic-AE", NAME})
        self.assertTrue(all(r["raw"] == "raw" for r in tool.scan_exports(self.root)["exports"]))

    def test_unusable_labels_are_ignored(self):
        self.generic()
        for i, change in enumerate(({"name": "a/b"}, {"requestToken": "other"}, {"schema": "x"})):
            self.label(**change)
            self.assertNotIn("mediaName", tool.export_paced(self.index, self.root / f"o{i}", formats=["exr"]))
        names.label_path(self.index).write_text("{", encoding="utf-8")
        self.assertIsNone(names.read_label(self.index))

    def test_preview_is_the_brightest_frame_the_review_names(self):
        report = self.library(preview=True, formats=["exr"])
        review = operation_review.review(self.index, self.root / "r" / "review.json", inspect_index, fan=True) or \
            json.loads((self.root / "r" / "review.json").read_bytes())
        self.assertEqual(report["preview"]["frame"], review["brightest"])
        self.assertEqual(report["preview"]["file"], f"{NAME}_预览.png")
        with Image.open(self.out / report["preview"]["file"]) as image:
            self.assertEqual((image.mode, image.size), ("RGBA", (report["preview"]["width"], report["preview"]["height"])))
            self.assertTrue(np.asarray(image)[..., 3].any())

    def test_preview_is_made_before_the_raw_data_is_deleted(self):
        report = self.library(preview=True, formats=["exr"], raw_action="delete")
        self.assertTrue((self.out / report["preview"]["file"]).is_file())
        self.assertEqual(self.row()["raw"], "deleted")

    def test_a_failed_preview_never_fails_the_export(self):
        for error in (ValueError("x"), OSError("disk"), MemoryError()):
            with mock.patch.object(still_export, "write_preview", side_effect=error):
                report = self.library(preview=True, formats=["exr"])
            self.assertIn("未生成预览图", report["previewSkipped"])
            self.assertNotIn("preview", report)
            self.assertEqual(self.row()["formats"], ["exr"])
            shutil.rmtree(self.out)

    def test_command_line_preview_and_choosing_another_frame(self):
        self.generic()
        self.label()
        out = self.root / names.LIBRARY / "绝伊甸" / NAME
        run = lambda *args: subprocess.run([sys.executable, "-X", "utf8", tool.__file__, "--index", str(self.index), *map(str, args)],
                                           capture_output=True, encoding="utf-8")
        made = run("--out", out, "--paced-operations", "--formats", "exr", "--preview")
        self.assertEqual(made.returncode, 0, made.stderr)
        report = json.loads((out / "sequence.json").read_bytes())
        shown = [f["index"] for f in self.record["frames"] if f["tileCount"] and f["index"] != report["preview"]["frame"]]
        other = run("--still", out, "--still-frame", shown[0], "--still-backing", "light", "--still-preview")
        self.assertEqual(other.returncode, 0, other.stderr)
        result = json.loads(other.stdout.strip().splitlines()[-1])
        self.assertEqual(Path(result["file"]), out / f"{NAME}_预览.png")
        changed = json.loads((out / "sequence.json").read_bytes())
        self.assertEqual((changed["preview"]["frame"], changed["preview"]["backing"], changed["preview"]["chosen"]),
                         (shown[0], "light", True))
        self.assertEqual({k: v for k, v in changed.items() if k != "preview"}, {k: v for k, v in report.items() if k != "preview"})
        still = run("--still", out, "--still-frame", shown[0])
        self.assertEqual(Path(json.loads(still.stdout.strip().splitlines()[-1])["file"]).name, f"{NAME}_{shown[0]:04}_dark.png")
        self.assertFalse([p for p in out.iterdir() if p.name.startswith(".")])
        # A foreign index must not change this export.
        self.record["requestToken"] = "changed"
        self.write_index()
        self.assertEqual(run("--still", out, "--still-frame", shown[0], "--still-preview").returncode, 1)
        self.assertEqual(json.loads((out / "sequence.json").read_bytes()), changed)

    def test_folder_compaction_ignores_labels_and_the_library(self):
        self.library(formats=["exr"])
        summary = raw_pack.compact_folder(self.root)
        self.assertEqual((summary["packed"], summary["errors"]), (1, []))
        self.assertTrue(names.label_path(self.index).is_file())


del BASE, GENERIC   # builders, not tests of this file


if __name__ == "__main__":
    unittest.main()
