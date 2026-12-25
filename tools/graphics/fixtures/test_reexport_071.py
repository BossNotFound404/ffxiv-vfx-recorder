"""0.7.1 regressions: all-or-nothing re-export overwrite and export integrity states.

Every failure case starts from a complete, working export and compares the
SHA-256 of every file in the folder before and after.
"""
import json
from pathlib import Path
import shutil
import unittest
from unittest import mock

import export_fan_ae
from export_fan_ae import (BACKUP_PREFIX, PendingRecovery, RollbackFailed, add_formats, export_paced, scan_exports,
                           verify_export)
import export_integrity
from test_fan_operations import FanOperationTests
from test_video_07 import FFMPEG, Release07Tests
import video_layers


def snapshot(folder):
    return {p.relative_to(folder).as_posix(): export_integrity.sha256_file(p)
            for p in sorted(Path(folder).rglob("*")) if p.is_file()}


def failing_move(should_fail):
    """move_with_retry that raises PermissionError for moves matching should_fail(source, target)."""
    original = export_fan_ae.move_with_retry

    def move(source, target, *args, **kwargs):
        if should_fail(Path(source), Path(target)):
            raise PermissionError(5, "Access is denied (injected)", str(source))
        return original(source, target, *args, **kwargs)
    return mock.patch.object(export_fan_ae, "move_with_retry", move)


def installing(rel):
    """Matches the move of the staged new item rel into the export folder."""
    def test(source, target):
        return source.parts[-len(Path(rel).parts):] == Path(rel).parts and source.parent.name != "x-generic-AE" \
            and ".fan-reexport-" in str(source) and BACKUP_PREFIX not in str(source) and "x-generic-AE" in str(target)
    return test


@unittest.skipIf(FFMPEG is None, "ffmpeg is not installed")
class TransactionalReexportTests(unittest.TestCase):
    width, height = 32, 18
    setUp = FanOperationTests.setUp
    write_index = FanOperationTests.write_index
    edge_tile = FanOperationTests.edge_tile
    write_frame = FanOperationTests.write_frame
    decode = FanOperationTests.decode
    make_paced = FanOperationTests.make_paced
    generic = Release07Tests.generic

    def complete_export(self):
        self.generic()
        self.out = self.root / "x-generic-AE"
        export_paced(self.index, self.out, formats=["exr", "h264"])
        self.before = snapshot(self.out)
        return self.out

    def assert_restored(self):
        self.assertEqual(snapshot(self.out), self.before)
        self.assertEqual(scan_exports(self.root)["exports"][0]["formats"], ["exr", "h264"])
        self.assertFalse([p for p in self.root.iterdir() if p.name.startswith(BACKUP_PREFIX)])

    def overwrite(self):
        return add_formats(self.index, self.out, ["exr", "h264"], overwrite=True)

    def test_old_layer_moved_away_new_layer_not_moved_in(self):
        self.complete_export()
        with failing_move(installing("01-multiply")), self.assertRaises(PermissionError):
            self.overwrite()
        self.assert_restored()

    def test_first_layer_replaced_second_fails(self):
        self.complete_export()
        with failing_move(installing("02-add")), self.assertRaises(PermissionError):
            self.overwrite()
        self.assert_restored()

    def test_both_layers_replaced_manifest_or_importer_fails(self):
        for name in ("sequence.json", "导入通用特效序列.jsx"):
            with self.subTest(name=name):
                if hasattr(self, "out"):
                    self.setUp()  # a fresh temporary root; the old one is cleaned up by addCleanup
                self.complete_export()
                with failing_move(installing(name)), self.assertRaises(PermissionError):
                    self.overwrite()
                self.assert_restored()

    def test_blocked_rollback_keeps_a_locatable_backup(self):
        self.complete_export()
        old_multiply = {k: v for k, v in self.before.items() if k.startswith("01-multiply/")}

        def fail(source, target):
            restoring = BACKUP_PREFIX in str(source) and source.name == "01-multiply" and "x-generic-AE" == target.parent.name
            return installing("02-add")(source, target) or restoring
        with failing_move(fail), self.assertRaises(RollbackFailed) as caught:
            self.overwrite()
        backup = Path(caught.exception.backup)
        self.assertIn(str(backup), str(caught.exception))
        self.assertTrue(backup.is_dir())
        journal = json.loads((backup / "journal.json").read_text(encoding="utf-8"))
        self.assertEqual(journal["state"], "rollback-failed")
        self.assertEqual({k: v for k, v in snapshot(backup).items() if k.startswith("01-multiply/")}, old_multiply)
        row = scan_exports(self.root)["exports"][0]
        self.assertEqual(row["interrupted"], str(backup))
        # Everything else was put back: the manifest still describes the old export.
        rest = {k: v for k, v in self.before.items() if not k.startswith("01-multiply/")}
        self.assertEqual({k: v for k, v in snapshot(self.out).items() if not k.startswith("01-multiply/")}, rest)

    def test_cli_reports_rollback_failure_with_the_backup_path(self):
        import sys
        self.complete_export()

        def fail(source, target):
            return installing("02-add")(source, target) or (
                BACKUP_PREFIX in str(source) and source.name == "01-multiply" and target.parent.name == "x-generic-AE")
        with failing_move(fail), mock.patch.object(sys, "argv", ["x", "--index", str(self.index), "--add-formats",
                                                                   str(self.out), "--formats", "exr,h264", "--overwrite"]):
            with self.assertRaises(SystemExit) as caught, mock.patch("sys.stderr") as err:
                export_fan_ae.main()
        self.assertEqual(caught.exception.code, 4)
        written = "".join(c.args[0] for c in err.write.call_args_list)
        self.assertIn(BACKUP_PREFIX, written)

    def test_success_points_manifest_importer_and_layers_at_the_new_files(self):
        self.complete_export()
        self.overwrite()
        report = json.loads((self.out / "sequence.json").read_text(encoding="utf-8"))
        self.assertEqual(len(report["reexports"]), 1)
        self.assertEqual(report["formats"], ["exr", "h264"])
        for rel, (size, sha) in report["integrity"]["files"].items():
            self.assertEqual(((self.out / rel).stat().st_size, export_integrity.sha256_file(self.out / rel)), (size, sha), rel)
        self.assertEqual(verify_export(self.out)["formatStates"]["h264"]["state"], "verified")
        self.assertFalse([p for p in self.root.iterdir() if p.name.startswith(".fan-reexport-")])


def failing_commit_write():
    """_write_journal that raises only when writing the final "committed" mark (Codex R1)."""
    original = export_fan_ae._write_journal

    def write(backup, journal):
        if journal.get("state") == "committed":
            raise OSError(28, "No space left on device (injected)")
        return original(backup, journal)
    return mock.patch.object(export_fan_ae, "_write_journal", write)


def restoring(name):
    """Matches moving the old item `name` from the backup back into the export folder."""
    return lambda source, target: BACKUP_PREFIX in str(source) and source.name == name and target.parent.name == "x-generic-AE"


@unittest.skipIf(FFMPEG is None, "ffmpeg is not installed")
class RecoveryPathTests(unittest.TestCase):
    """0.7.1 review (Codex R1/R2): commit-mark failure, pending recoveries without a manifest, re-export blocking."""
    width, height = 32, 18
    setUp = FanOperationTests.setUp
    write_index = FanOperationTests.write_index
    edge_tile = FanOperationTests.edge_tile
    write_frame = FanOperationTests.write_frame
    decode = FanOperationTests.decode
    make_paced = FanOperationTests.make_paced
    generic = Release07Tests.generic
    complete_export = TransactionalReexportTests.complete_export
    assert_restored = TransactionalReexportTests.assert_restored
    overwrite = TransactionalReexportTests.overwrite

    def run_cli(self, *args):
        import sys
        with mock.patch.object(sys, "argv", ["x", *map(str, args)]), mock.patch("sys.stderr") as err, \
                mock.patch("sys.stdout") as out:
            try:
                export_fan_ae.main()
                code = 0
            except SystemExit as exc:
                code = exc.code
        return code, "".join(c.args[0] for c in err.write.call_args_list), "".join(c.args[0] for c in out.write.call_args_list)

    def scan_cli(self):
        target = self.root.parent / f"{self.root.name}-scan.json"
        code, _, _ = self.run_cli("--scan-exports", self.root, "--json-out", target)
        self.assertEqual(code, 0)
        try:
            return json.loads(target.read_text(encoding="utf-8"))["exports"]
        finally:
            target.unlink()

    def leave_failed_rollback(self):
        """Commit mark fails and restoring the old 01-multiply fails too: a pending recovery."""
        self.complete_export()
        with failing_commit_write(), failing_move(restoring("01-multiply")), self.assertRaises(RollbackFailed) as caught:
            self.overwrite()
        return Path(caught.exception.backup)

    def recover_by_hand(self, backup):
        shutil.move(str(backup / "01-multiply"), str(self.out / "01-multiply"))
        shutil.rmtree(backup)

    # R1 ------------------------------------------------------------------
    def test_r1_commit_mark_fails_then_restored(self):
        self.complete_export()
        with failing_commit_write(), self.assertRaises(OSError):
            self.overwrite()
        self.assert_restored()
        row = scan_exports(self.root)["exports"][0]
        self.assertIsNone(row["interrupted"])
        self.overwrite()  # the same folder still works
        self.assertEqual(verify_export(self.out)["formatStates"]["h264"]["state"], "verified")

    def test_r1_commit_mark_fails_cli_reports_restored(self):
        self.complete_export()
        with failing_commit_write():
            code, err, _ = self.run_cli("--index", self.index, "--add-formats", self.out, "--formats", "exr,h264", "--overwrite")
        self.assertEqual(code, 1)
        self.assertIn("已恢复为补导出之前的状态", err)
        self.assert_restored()

    def test_r1_commit_mark_fails_and_restore_fails(self):
        backup = self.leave_failed_rollback()
        self.assertTrue(backup.is_dir())
        journal = json.loads((backup / "journal.json").read_text(encoding="utf-8"))
        self.assertEqual(journal["state"], "rollback-failed")
        self.assertIn("OSError", journal["error"])
        # the old layer is kept in the backup, byte for byte
        old = {k: v for k, v in self.before.items() if k.startswith("01-multiply/")}
        self.assertEqual({k: v for k, v in snapshot(backup).items() if k.startswith("01-multiply/")}, old)
        rows = self.scan_cli()
        self.assertEqual([r["interrupted"] for r in rows], [str(backup)])
        # everything else is the old export again
        rest = {k: v for k, v in self.before.items() if not k.startswith("01-multiply/")}
        self.assertEqual({k: v for k, v in snapshot(self.out).items() if not k.startswith("01-multiply/")}, rest)
        self.recover_by_hand(backup)
        self.assertEqual(snapshot(self.out), self.before)
        self.overwrite()
        self.assertIsNone(scan_exports(self.root)["exports"][0]["interrupted"])

    def test_first_journal_write_fails_leaves_nothing(self):
        self.complete_export()
        original = export_fan_ae._write_journal

        def write(backup, journal):
            if not journal["backedUp"] and journal["state"] == "replacing":
                raise OSError(28, "No space left on device (injected)")
            return original(backup, journal)
        with mock.patch.object(export_fan_ae, "_write_journal", write), self.assertRaises(OSError):
            self.overwrite()
        self.assert_restored()

    # re-export blocking --------------------------------------------------
    def test_pending_recovery_blocks_reexport_function_and_cli(self):
        backup = self.leave_failed_rollback()
        after_failure = snapshot(self.out)
        with self.assertRaises(PendingRecovery) as caught:
            self.overwrite()
        self.assertIn(str(backup), str(caught.exception))
        code, err, _ = self.run_cli("--index", self.index, "--add-formats", self.out, "--formats", "prores")
        self.assertEqual(code, 4)
        self.assertIn(str(backup), err)
        self.assertEqual(snapshot(self.out), after_failure)
        self.assertTrue(backup.is_dir())

    # R2 ------------------------------------------------------------------
    def test_r2_pending_listed_without_or_with_broken_manifest(self):
        for problem in ("missing", "unreadable"):
            with self.subTest(problem=problem):
                if hasattr(self, "out"):
                    self.setUp()
                backup = self.leave_failed_rollback()
                manifest = self.out / "sequence.json"
                if problem == "missing":
                    manifest.unlink()
                else:
                    manifest.write_bytes(b"{not json")
                rows = self.scan_cli()
                self.assertEqual(len(rows), 1)
                row = rows[0]
                self.assertEqual((row["name"], row["interrupted"], row["manifest"], row["frames"], row["formats"]),
                                 ("x-generic-AE", str(backup), problem, None, []))
                self.assertIn(str(backup), row["next"])
                code, err, _ = self.run_cli("--index", self.index, "--add-formats", self.out, "--formats", "h264")
                self.assertEqual(code, 4)
                self.assertIn(str(backup), err)

    def write_journal(self, name, folder, state):
        backup = self.root / f"{BACKUP_PREFIX}{name}"
        backup.mkdir()
        (backup / "journal.json").write_text(json.dumps({"schema": "reexport-journal/1", "folder": folder,
                                                         "state": state}), encoding="utf-8")
        return backup

    def test_r2_duplicates_merged_and_missing_folder_listed(self):
        self.complete_export()
        older = self.write_journal("a", "x-generic-AE", "replacing")
        newer = self.write_journal("b", "x-generic-AE", "rollback-failed")
        import os
        os.utime(older, (1_000_000, 1_000_000))
        gone = self.write_journal("c", "gone-generic-AE", "replacing")
        for state in ("committed", "rolled-back"):
            self.write_journal("d-" + state, "x-generic-AE", state)
        self.write_journal("e", "../escape", "replacing")
        self.write_journal("f", "a\\b", "replacing")
        rows = {r["name"]: r for r in self.scan_cli()}
        self.assertEqual(sorted(rows), ["gone-generic-AE", "x-generic-AE"])
        self.assertEqual(rows["x-generic-AE"]["interruptedBackups"], [str(newer), str(older)])
        self.assertEqual(rows["x-generic-AE"]["interrupted"], str(newer))
        self.assertEqual(rows["x-generic-AE"]["manifest"], "ok")
        self.assertEqual((rows["gone-generic-AE"]["manifest"], rows["gone-generic-AE"]["interrupted"]),
                         ("folder-missing", str(gone)))
        self.assertIn("另有 1 个", export_fan_ae.pending_recovery_text(rows["x-generic-AE"]["interruptedBackups"]))
        # the user deals with the backups: normal scanning and re-export again
        for b in (older, newer, gone):
            shutil.rmtree(b)
        row = scan_exports(self.root)["exports"][0]
        self.assertEqual((row["interrupted"], row["formats"]), (None, ["exr", "h264"]))
        self.overwrite()


@unittest.skipIf(FFMPEG is None, "ffmpeg is not installed")
class IntegrityTests(unittest.TestCase):
    width, height = 32, 18
    setUp = FanOperationTests.setUp
    write_index = FanOperationTests.write_index
    edge_tile = FanOperationTests.edge_tile
    write_frame = FanOperationTests.write_frame
    decode = FanOperationTests.decode
    make_paced = FanOperationTests.make_paced
    generic = Release07Tests.generic

    def export(self, legacy=False):
        self.generic()
        self.out = self.root / "x-generic-AE"
        export_paced(self.index, self.out, formats=["exr", "h264"])
        if legacy:  # a 0.7.0 export has no integrity record
            path = self.out / "sequence.json"
            report = json.loads(path.read_text(encoding="utf-8"))
            report.pop("integrity")
            path.write_text(json.dumps(report, indent=2), encoding="utf-8")
        return self.out

    def states(self):
        return scan_exports(self.root)["exports"][0]["formatStates"]

    def test_new_export_records_every_layer_file(self):
        self.export()
        report = json.loads((self.out / "sequence.json").read_text(encoding="utf-8"))
        frames = len(report["sourceFrames"])
        self.assertEqual(sorted(report["integrity"]["files"]),
                         sorted(export_integrity.expected_files("exr", frames) + export_integrity.expected_files("h264", frames)))
        self.assertEqual({k: v["state"] for k, v in self.states().items()}, {"exr": "found", "h264": "found", "prores": "missing"})
        self.assertEqual({k: v["state"] for k, v in verify_export(self.out)["formatStates"].items()},
                         {"exr": "verified", "h264": "verified", "prores": "missing"})

    def test_normal_legacy_export_is_still_usable(self):
        self.export(legacy=True)
        states = self.states()
        self.assertEqual((states["exr"]["state"], states["h264"]["state"]), ("found", "found"))
        self.assertIn("旧版", states["h264"]["detail"])
        self.assertEqual(scan_exports(self.root)["exports"][0]["formats"], ["exr", "h264"])
        full = verify_export(self.out, str(FFMPEG))["formatStates"]
        self.assertEqual((full["exr"]["state"], full["h264"]["state"]), ("verified", "verified"))

    def test_one_byte_and_truncated_mp4_are_damaged(self):
        for legacy in (False, True):
            for cut in ("one-byte", "half"):
                with self.subTest(legacy=legacy, cut=cut):
                    if hasattr(self, "out"):
                        self.setUp()
                    self.export(legacy=legacy)
                    for layer in ("multiply", "add"):
                        path = self.out / video_layers.video_paths("h264")[layer]
                        data = path.read_bytes()
                        path.write_bytes(data[:1] if cut == "one-byte" else data[:len(data) // 2])
                    self.assertEqual(self.states()["h264"]["state"], "damaged")
                    self.assertNotIn("h264", scan_exports(self.root)["exports"][0]["formats"])

    def test_missing_layer_is_damaged(self):
        self.export(legacy=True)
        (self.out / video_layers.video_paths("h264")["add"]).unlink()
        state = self.states()["h264"]
        self.assertEqual(state["state"], "damaged")
        self.assertIn("缺少 1 个文件", state["detail"])

    def test_exr_missing_frame_with_a_misnamed_file_of_the_same_count(self):
        for legacy in (False, True):
            with self.subTest(legacy=legacy):
                if hasattr(self, "out"):
                    self.setUp()  # a fresh temporary root; the old one is cleaned up by addCleanup
                self.export(legacy=legacy)
                folder = self.out / "01-multiply"
                count = len(list(folder.glob("*.exr")))
                shutil.copy(folder / "multiply_000001.exr", folder / "multiply_000002 (1).exr")
                (folder / "multiply_000002.exr").unlink()
                self.assertEqual(len(list(folder.glob("*.exr"))), count)  # 0.7.0 counted files: still "complete"
                state = self.states()["exr"]
                self.assertEqual(state["state"], "damaged")
                self.assertIn("多出", state["detail"])
                self.assertIn("缺少", state["detail"])

    def test_same_size_corruption_is_caught_by_the_full_check_only(self):
        self.export()
        path = self.out / video_layers.video_paths("h264")["multiply"]
        data = bytearray(path.read_bytes())
        data[-1] ^= 0xFF
        path.write_bytes(bytes(data))
        self.assertEqual(self.states()["h264"]["state"], "found")
        full = verify_export(self.out)["formatStates"]["h264"]
        self.assertEqual(full["state"], "damaged")
        self.assertIn("SHA-256", full["detail"])

    def test_damaged_format_can_be_exported_again_once_confirmed(self):
        self.export()
        path = self.out / video_layers.video_paths("h264")["add"]
        path.write_bytes(b"x")
        with self.assertRaisesRegex(FileExistsError, "不完整"):   # S9b: it may be the user's own edit
            add_formats(self.index, self.out, ["h264"])
        self.assertEqual(path.read_bytes(), b"x")
        add_formats(self.index, self.out, ["h264"], overwrite=True)
        self.assertEqual(verify_export(self.out)["formatStates"]["h264"]["state"], "verified")


if __name__ == "__main__":
    unittest.main()
