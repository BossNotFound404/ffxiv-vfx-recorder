"""Found by the review before the 0.8.0 release: a success was reported, or files went, when something was missing.

Every case was first reproduced against 0.8.0-rc3.
"""
import json
import os
from pathlib import Path
import shutil
import unittest
from unittest import mock

import export_fan_ae as tool
import raw_pack
import space
import test_s9
import test_space


class Exports(unittest.TestCase):
    width, height = 32, 18
    _base = test_s9.LibraryTests
    setUp, generic, label, library = _base.setUp, _base.generic, _base.label, _base.library
    write_index, edge_tile, write_frame, decode, make_paced = (
        _base.write_index, _base.edge_tile, _base.write_frame, _base.decode, _base.make_paced)

    def files(self):
        return {p.relative_to(self.root).as_posix(): p.read_bytes() for p in self.root.rglob("*") if p.is_file()}

    # Deleting the raw data after an export cannot be undone.
    def test_raw_data_is_only_deleted_after_a_complete_export(self):
        self.generic()
        out, real = self.root / "out", tool.move_with_retry
        before = self.files()

        def cut(path):
            path.write_bytes(path.read_bytes()[:-1] + b"?")   # the same size
        for damage in (Path.unlink, cut):
            def move(source, target, *rest, **options):
                real(source, target, *rest, **options)
                if Path(target) == out:
                    damage(sorted(out.rglob("multiply_*.exr"))[0])
            with mock.patch.object(tool, "move_with_retry", move):
                report = tool.export_paced(self.index, out, formats=["exr"], raw_action="delete")
            self.assertEqual(report["rawArchive"]["action"], "delete")
            self.assertIn("没有通过核对", report["rawArchive"]["error"])
            shutil.rmtree(out)
            self.assertEqual(self.files(), before)
        report = tool.export_paced(self.index, out, formats=["exr"], raw_action="delete")
        self.assertTrue(report["rawArchive"]["deleted"])
        self.assertEqual(tool.raw_status(self.index), "deleted")

    # Exporting more formats: all or nothing, also when a file goes missing on the way.
    def missing_after(self, spoil):
        self.library(formats=["exr"])
        before, real, done = self.files(), tool._write_journal, []

        def write(backup, journal):
            if len(journal["installed"]) == 2 and not done:
                done.append(spoil(self.out / "02-add" / "add_000001.exr"))
            return real(backup, journal)
        with mock.patch.object(tool, "_write_journal", write), self.assertRaises(OSError):
            tool.add_formats(self.index, self.out, ["exr"], overwrite=True)
        self.assertTrue(done)
        self.assertEqual(self.files(), before)

    def test_a_new_file_that_goes_missing_restores_the_old_ones(self):
        self.missing_after(lambda path: path.unlink() or 1)

    def test_a_new_file_that_is_cut_short_restores_the_old_ones(self):
        self.missing_after(lambda path: path.write_bytes(b"v/1\x01") or 1)

    def test_a_file_in_the_place_of_a_layer_folder_is_not_replaced(self):
        self.library(formats=["exr"])
        shutil.rmtree(self.out / "01-multiply")
        (self.out / "01-multiply").write_bytes(b"mine")
        before = self.files()
        for overwrite in (False, True):
            with self.assertRaises(OSError):
                tool.add_formats(self.index, self.out, ["exr"], overwrite=overwrite)
            self.assertEqual(self.files(), before)

    def test_an_old_layer_with_other_letter_case_does_not_replace_the_new_one(self):
        self.library(formats=["exr"])
        old = self.out / "01-multiply" / "multiply_000001.exr"
        old.rename(old.with_name("t"))
        old.with_name("t").rename(old.with_name("Multiply_000001.EXR"))
        old.write_bytes(old.read_bytes() + b"old")
        tool.add_formats(self.index, self.out, ["exr"], overwrite=True)
        state = tool.verify_export(self.out)["formatStates"]["exr"]
        self.assertEqual(state["state"], "verified", state)

    # One broken file does not hide the rest.
    def test_a_broken_manifest_or_index_does_not_stop_the_scan(self):
        self.library(formats=["exr"])
        broken = self.out.with_name("broken")
        shutil.copytree(self.out, broken)
        manifest = json.loads((broken / "sequence.json").read_bytes())
        for change in ({"sourceFrames": None}, {"sourceFrames": 3}, {"integrity": {"schema": "export-integrity/1", "files": []}},
                       {"nativeIndexFile": "a\0b"}, {"label": {"preset": 3}}, {"timelineSourceIndices": [0], "outputFps": "60"}):
            (broken / "sequence.json").write_text(json.dumps({**manifest, **change}), encoding="utf-8")
            rows = {row["name"]: row for row in tool.scan_exports(self.root)["exports"]}
            self.assertEqual(rows[self.out.name]["formats"], ["exr"], change)
        shutil.rmtree(broken)
        for text in ("[]", "3", '{"frames": [1]}', '{"frames": 4}', "{"):
            self.index.write_text(text, encoding="utf-8")
            self.assertEqual([row["raw"] for row in tool.scan_exports(self.root)["exports"]], ["incomplete"], text)

    def test_a_stranger_with_a_similar_name_does_not_stop_the_space_count(self):
        self.generic()
        for name in ("draws-note.json", "draws-.json", "draws-1-2.json.x.json"):
            (self.root / name).write_text("{}", encoding="utf-8")
        before = self.files()
        self.assertEqual(space.scan(self.root)["archives"]["count"], 0)
        self.assertEqual(space.clean(self.root, ["diagnostics"], log=lambda *_: None)["failed"], 0)
        self.assertEqual(self.files(), before)

    def test_a_reexport_record_without_content_counts_as_unfinished(self):
        self.library(formats=["exr"])
        backup = self.out.parent / f"{tool.BACKUP_PREFIX}{self.out.name}-20261216-000000-1"
        backup.mkdir()
        for text in ("{}", "[]", '{"state": "replacing"}', '{"folder": 3, "state": 5}'):
            (backup / "journal.json").write_text(text, encoding="utf-8")
            self.assertEqual(tool.interrupted_reexports(self.out.parent), {self.out.name: [str(backup)]}, text)
        (backup / "journal.json").write_text('{"state": "committed"}', encoding="utf-8")
        self.assertEqual(tool.interrupted_reexports(self.out.parent), {})


class PutBackTests(test_space.DiagnosticTests):
    def test_only_what_the_archive_holds_is_removed(self):
        frames, archive = self.with_reference()
        space.clean(self.root, ["diagnostics"], log=lambda *_: None)
        back = {self.root / f"{self.index.name}.frame-0.{kind}": kind.encode() * 9 for kind in ("fanref", "fanstage")}
        frame = self.root / f"{self.index.name}.frame-0.fanop"
        for path, data in {**back, frame: frames[frame.name]}.items():
            path.write_bytes(data)
        result = raw_pack.pack(self.index)
        self.assertEqual((result["resumed"], result["removedOriginals"]), (True, 1))
        self.assertFalse(frame.exists())
        self.assertEqual({path: path.read_bytes() for path in back}, back)
        self.assert_intact(frames)


for name in [n for n in dir(test_space.DiagnosticTests) if n.startswith("test_")]:   # run in test_space already
    setattr(PutBackTests, name, None)


if __name__ == "__main__":
    unittest.main()
