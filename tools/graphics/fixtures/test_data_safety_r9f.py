"""R9f regressions: raw data and earlier exports survive concurrent tools, missing files and failed deletions.

Every case was first reproduced against R9e, where it lost data or reported a wrong state.
"""
import json
from pathlib import Path
import shutil
import subprocess
import sys
import unittest
from unittest import mock

import export_fan_ae
import raw_pack
import video_layers
from test_fan_operations import FanOperationTests
from test_reexport_071 import BACKUP_PREFIX, snapshot
from test_video_07 import FFMPEG, Release07Tests


class Recording(unittest.TestCase):
    width, height = 32, 18
    setUp = FanOperationTests.setUp
    write_index = FanOperationTests.write_index
    edge_tile = FanOperationTests.edge_tile
    write_frame = FanOperationTests.write_frame
    decode = FanOperationTests.decode
    make_paced = FanOperationTests.make_paced
    generic = Release07Tests.generic

    def raw(self):
        return {p.name: p.read_bytes() for p in self.root.glob("*.fanop")}

    def assert_intact(self, before):
        """Every payload is still readable, from its file or from the archive."""
        for name, data in before.items():
            self.assertEqual(raw_pack.frame_bytes(self.root / name), data)


class RawDataTests(Recording):
    def test_packing_during_an_unpack_is_refused(self):
        self.generic()
        before, archive = self.raw(), raw_pack.pack_path(self.index)
        raw_pack.pack(self.index)
        real, refused = Path.unlink, []

        def unlink(path, *args, **kwargs):
            if path == archive and not refused:
                with self.assertRaises(raw_pack.RawDataBusy):
                    raw_pack.pack(self.index)
                refused.append(1)
            return real(path, *args, **kwargs)
        with mock.patch.object(Path, "unlink", unlink):
            raw_pack.unpack(self.index)
        self.assertTrue(refused)
        self.assertEqual(self.raw(), before)

    def test_another_process_cannot_touch_a_recording_being_packed(self):
        self.generic()
        before, answers = self.raw(), []
        code = "import sys, pathlib, raw_pack\nfor f in (raw_pack.pack, raw_pack.unpack, raw_pack.delete_raw):\n" \
               "    try: f(pathlib.Path(sys.argv[1])); print('ran')\n    except raw_pack.RawDataBusy: print('busy')"

        def during(phase, done, total):
            if not answers:
                run = subprocess.run([sys.executable, "-X", "utf8", "-c", code, str(self.index)], capture_output=True,
                                     text=True, encoding="utf-8", cwd=Path(raw_pack.__file__).parent, timeout=60)
                answers.append(run.stdout.split() or run.stderr)
        raw_pack.pack(self.index, during)
        self.assertEqual(answers, [["busy"] * 3])
        self.assert_intact(before)

    def test_lock_is_gone_afterwards_and_a_stale_lock_file_does_not_block(self):
        self.generic()
        lock = self.index.with_name(self.index.name + ".raw-lock")
        lock.write_bytes(b"left by a power cut")
        raw_pack.pack(self.index)
        self.assertFalse(lock.exists())
        raw_pack.unpack(self.index)
        self.assertFalse(lock.exists())

    def test_failed_deletion_keeps_the_recording_exportable(self):
        for packed in (False, True):
            with self.subTest(packed=packed):
                self.setUp()
                self.generic()
                before = self.raw()
                if packed:
                    raw_pack.pack(self.index)
                real = Path.unlink

                def unlink(path, *args, **kwargs):
                    if path.suffix in (".fanop", ".fanpack"):
                        raise PermissionError(13, "in use (injected)", str(path))
                    return real(path, *args, **kwargs)
                with mock.patch.object(Path, "unlink", unlink), self.assertRaises(OSError):
                    raw_pack.delete_raw(self.index)
                self.assertEqual(export_fan_ae.raw_status(self.index), "packed" if packed else "raw")
                self.assertFalse(raw_pack.deleted_marker(self.index).exists())
                self.assert_intact(before)

    def test_partly_failed_deletion_is_reported_and_can_be_finished(self):
        self.generic()
        kept, real = sorted(self.root.glob("*.fanop"))[0], Path.unlink

        def unlink(path, *args, **kwargs):
            if path == kept:
                raise PermissionError(13, "in use (injected)", str(path))
            return real(path, *args, **kwargs)
        with mock.patch.object(Path, "unlink", unlink), self.assertRaises(OSError):
            raw_pack.delete_raw(self.index)
        self.assertEqual([p.name for p in self.root.glob("*.fanop")], [kept.name])
        self.assertEqual(export_fan_ae.raw_status(self.index), "deleted")
        sums = json.loads(raw_pack.deleted_marker(self.index).read_text(encoding="utf-8"))["frameSha256"]
        raw_pack.delete_raw(self.index)
        self.assertFalse(list(self.root.glob("*.fanop")))
        # The checksums taken before the first attempt are not lost by the second one.
        self.assertEqual(json.loads(raw_pack.deleted_marker(self.index).read_text(encoding="utf-8"))["frameSha256"], sums)

    def test_deletion_refuses_another_recordings_data(self):
        self.generic()
        before = self.raw()
        with self.assertRaises(ValueError):
            raw_pack.delete_raw(self.index, expected_sha256="0" * 64)
        raw_pack.pack(self.index)
        self.index.write_bytes(self.index.read_bytes() + b"\n")   # no longer the index the archive was made for
        with self.assertRaises(ValueError):
            raw_pack.delete_raw(self.index)
        self.assertTrue(raw_pack.pack_path(self.index).exists())
        self.assert_intact(before)

    def test_unrelated_json_does_not_stop_the_whole_folder(self):
        self.generic()
        for name, text in (("a", "[]"), ("b", "3"), ("c", "null"), ("d", "{broken"),
                           ("e", json.dumps({"schema": raw_pack.RECORDING_SCHEMAS[0], "frames": [1]}))):
            (self.root / f"{name}.json").write_text(text, encoding="utf-8")
        summary = raw_pack.compact_folder(self.root, log=lambda *_: None)
        self.assertEqual((summary["packed"], summary["errors"]), (1, []))


@unittest.skipIf(FFMPEG is None, "ffmpeg is not installed")
class ReexportSafetyTests(Recording):
    def complete_export(self):
        self.generic()
        self.out = self.root / "x-generic-AE"
        export_fan_ae.export_paced(self.index, self.out, formats=["exr", "h264"])
        self.before = snapshot(self.out)

    def add(self, *formats):
        return export_fan_ae.add_formats(self.index, self.out, list(formats), overwrite=True)

    def assert_unchanged(self):
        self.assertEqual(snapshot(self.out), self.before)
        self.assertFalse([p for p in self.root.iterdir() if p.name.startswith(BACKUP_PREFIX)])

    def test_permission_to_replace_a_video_never_covers_the_exr_files(self):
        self.complete_export()
        next((self.out / "02-add").glob("*.exr")).write_bytes(b"edited by hand")
        self.before = snapshot(self.out)
        with mock.patch.object(video_layers, "find_ffmpeg", lambda *_: (None, "找不到 ffmpeg。")):
            with self.assertRaises(ValueError) as caught:
                self.add("h264")
        self.assertIn("找不到 ffmpeg", str(caught.exception))
        self.assert_unchanged()

    def test_without_ffmpeg_exr_is_still_made_where_there_is_none(self):
        self.generic()
        self.out = self.root / "x-generic-AE"
        export_fan_ae.export_paced(self.index, self.out, formats=["h264"])
        with mock.patch.object(video_layers, "find_ffmpeg", lambda *_: (None, "找不到 ffmpeg。")):
            self.assertEqual(self.add("prores")["added"], ["exr"])

    def test_new_files_that_vanish_leave_the_old_export_alone(self):
        self.complete_export()
        real = export_fan_ae.replace_items
        for victim in ("02-add", "02-add/add_000002.exr", "sequence.json"):
            with self.subTest(victim=victim):
                def replace(folder, staged, items, *args, **kwargs):
                    path = staged / victim
                    shutil.rmtree(path) if path.is_dir() else path.unlink()
                    return real(folder, staged, items, *args, **kwargs)
                with mock.patch.object(export_fan_ae, "replace_items", replace), self.assertRaises(OSError):
                    self.add("exr")
                self.assert_unchanged()

    def test_a_file_saved_into_a_layer_folder_at_the_last_moment_is_kept(self):
        self.complete_export()
        real = export_fan_ae.replace_items

        def replace(*args, **kwargs):
            (self.out / "02-add" / "我的蒙版.png").write_bytes(b"mine")
            return real(*args, **kwargs)
        with mock.patch.object(export_fan_ae, "replace_items", replace):
            self.add("exr")
        self.assertEqual((self.out / "02-add" / "我的蒙版.png").read_bytes(), b"mine")

    def test_two_reexports_of_one_folder_do_not_overlap(self):
        self.complete_export()
        real, refused = export_fan_ae.replace_items, []

        def replace(*args, **kwargs):
            if not refused:
                refused.append(1)
                with self.assertRaises(raw_pack.RawDataBusy):
                    self.add("prores")
            return real(*args, **kwargs)
        with mock.patch.object(export_fan_ae, "replace_items", replace):
            self.add("h264")
        self.assertTrue(refused)
        self.assertFalse([p.name for p in self.root.iterdir() if p.name.endswith(".lock")])
        self.add("prores")

    def test_a_damaged_journal_still_announces_its_backup(self):
        self.complete_export()
        for number, text in enumerate(("{broken", "")):
            backup = self.root / f"{BACKUP_PREFIX}x-generic-AE-20261225-12000{number}-77"
            (backup / "01-multiply").mkdir(parents=True)
            (backup / "journal.json").write_text(text, encoding="utf-8")
            self.assertEqual(export_fan_ae.interrupted_reexports(self.root), {"x-generic-AE": [str(backup)]})
            with self.assertRaises(export_fan_ae.PendingRecovery):
                self.add("h264")
            shutil.rmtree(backup)

    def test_failed_deletion_after_an_export_says_so(self):
        self.generic()
        with mock.patch.object(raw_pack, "delete_raw", side_effect=OSError("占用")):
            result = export_fan_ae.export_paced(self.index, self.root / "y-generic-AE", formats=["exr"], raw_action="delete")
        self.assertEqual((result["rawArchive"]["action"], result["rawArchive"]["error"]), ("delete", "占用"))


if __name__ == "__main__":
    unittest.main()
