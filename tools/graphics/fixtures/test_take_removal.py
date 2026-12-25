"""Deleting takes and a library somewhere else. The recycle bin itself is stood in for."""
import json
from pathlib import Path
import shutil
import sys
import tempfile
import unittest
from unittest import mock

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
sys.path.insert(0, str(Path(__file__).resolve().parent))
import export_fan_ae as tool  # noqa: E402
import recording_name as names  # noqa: E402
import take_removal  # noqa: E402
import test_s9  # noqa: E402

LEFT = (".arm", ".ready.json", ".recording.json", ".shot.json", ".swapchain.rgba8", ".frame-0.fanref")


class RemovalTests(unittest.TestCase):
    width, height = 32, 18
    _base = test_s9.LibraryTests
    setUp, generic, label, _library = _base.setUp, _base.generic, _base.label, _base.library
    write_index, edge_tile, write_frame, decode, make_paced = (
        _base.write_index, _base.edge_tile, _base.write_frame, _base.decode, _base.make_paced)

    def take(self):
        """An export in the library whose recording has the recorder's own file names."""
        self._library(formats=["exr"])
        name, old = "draws-4-1-shot-5.json", self.index
        for path in list(self.root.iterdir()):
            if path.is_file() and path.name.startswith(old.name):
                path.rename(self.root / (name + path.name[len(old.name):]))
        self.index = self.root / name
        self.index.write_text(self.index.read_text(encoding="utf-8").replace(old.name, name), encoding="utf-8")
        manifest = json.loads((self.out / "sequence.json").read_bytes())
        manifest["nativeIndex"] = manifest["nativeIndexFile"] = name
        manifest["nativeIndexSha256"] = names.index_hash(self.index)
        (self.out / "sequence.json").write_text(json.dumps(manifest), encoding="utf-8")
        for rest in LEFT:
            (self.root / (name + rest)).write_bytes(b"x" * 10)
        (self.root / "draws-4-1-shot-5-review").mkdir()
        (self.root / "draws-4-1-shot-5-review" / "a.png").write_bytes(b"x")
        self.others = [self.root / n for n in ("draws-4-1-shot-55.json", "draws-4-1-shot-55.json.fanpack", "draws-14-1-shot-5.json", "notes.txt")]
        for path in self.others:
            path.write_bytes(b"other")

    def remove(self, folders, recycle=None, problem=None, library=None):
        def away(paths):
            for path in paths:
                shutil.rmtree(path) if path.is_dir() else path.unlink()
        with mock.patch.object(take_removal, "recycle", recycle or away), \
                mock.patch.object(take_removal, "bin_problem", lambda *_: problem):
            return take_removal.remove(tool.scan_exports(self.root, library)["exports"], folders, log=lambda *_: None)

    def files(self):
        return {p.relative_to(self.root): p.read_bytes() for p in self.root.rglob("*") if p.is_file()}

    def test_nothing_of_the_take_is_left_and_nothing_else_goes(self):
        self.take()
        row = tool.scan_exports(self.root)["exports"][0]
        own = sum(p.stat().st_size for p in self.root.rglob("*") if p.is_file() and p not in self.others and
                  (p.is_relative_to(self.out) or p.relative_to(self.root).parts[0].startswith("draws-4-1-shot-5")))
        self.assertEqual((row["bytes"], row["effect"]), (own, "vfx/a.avfx"))
        result = self.remove([self.out])
        self.assertEqual((result["removed"], result["failed"], result["bytes"]), (1, 0, row["bytes"]))
        self.assertEqual({p.name for p in self.root.iterdir() if p.name.startswith("draws-")}, {p.name for p in self.others if p.name.startswith("draws-")})
        self.assertTrue(all(p.read_bytes() == b"other" for p in self.others))
        self.assertFalse(self.out.parent.exists())   # the group was empty
        self.assertTrue((self.root / names.LIBRARY).is_dir())
        self.assertEqual(tool.scan_exports(self.root)["exports"], [])

    def test_raw_data_stays_while_another_export_needs_it(self):
        self.take()
        copy = self.out.with_name("copy")
        shutil.copytree(self.out, copy)
        self.assertEqual(self.remove([self.out])["removed"], 1)
        self.assertTrue(self.index.is_file())
        self.assertEqual(self.remove([copy])["removed"], 1)
        self.assertFalse(self.index.exists())

    def test_both_exports_at_once_take_the_raw_data_along(self):
        self.take()
        copy = self.out.with_name("copy")
        shutil.copytree(self.out, copy)
        self.assertEqual(self.remove([copy, self.out])["removed"], 2)
        self.assertFalse(self.index.exists())

    def test_what_cannot_go_stays_whole(self):
        self.take()
        before = self.files()
        for reason, change in (("回收站", dict(problem="回收站放不下")), ("没有它", dict(folders=[self.root / "elsewhere"])),
                               ("没有它", dict(folders=[self.out.parent])), ("没有它", dict(folders=[self.root]))):
            result = self.remove(**{"folders": [self.out], **change})
            self.assertEqual((result["removed"], result["failed"]), (0, 1))
            self.assertIn(reason, result["errors"][0])
        for used in (self.out / "sequence.json", Path(str(self.index) + ".shot.json")):
            with open(used, "r+b"):
                self.assertIn("正被其他程序使用", self.remove([self.out])["errors"][0])
        self.assertEqual(self.files(), before)
        self.index.write_bytes(self.index.read_bytes() + b" ")
        self.assertIn("对不上", self.remove([self.out])["errors"][0])
        self.assertTrue(self.out.is_dir())

    def test_one_failure_does_not_stop_the_rest(self):
        self.take()
        result = self.remove([self.root / "gone", self.out])
        self.assertEqual((result["removed"], result["failed"]), (1, 1))

    def test_an_unfinished_reexport_is_not_deleted(self):
        self.take()
        backup = self.out.parent / f"{tool.BACKUP_PREFIX}{self.out.name}-20261216-000000-1"
        backup.mkdir()
        (backup / "journal.json").write_text(json.dumps({"folder": self.out.name, "state": "replacing"}), encoding="utf-8")
        self.assertIn("补导出", self.remove([self.out])["errors"][0])
        self.assertTrue(self.out.is_dir() and self.index.is_file())

    def test_a_library_somewhere_else(self):
        self.take()
        with tempfile.TemporaryDirectory() as place:
            place = Path(place)
            (place / "绝伊甸").mkdir()
            moved = place / "绝伊甸" / self.out.name
            shutil.copytree(self.out, moved)
            rows = {row["folder"]: row for row in tool.scan_exports(self.root, place)["exports"]}
            self.assertEqual(set(rows), {str(self.out), str(moved)})   # the old place is still listed
            self.assertEqual((rows[str(moved)]["group"], rows[str(moved)]["index"], rows[str(moved)]["raw"]), ("绝伊甸", str(self.index), "raw"))
            self.assertEqual(self.remove([self.out, moved], library=place)["removed"], 2)
            self.assertFalse(self.index.exists() or moved.exists())
            self.assertTrue(place.is_dir())
        self.assertEqual(tool.scan_exports(self.root, place)["exports"], [])   # a drive that is not there

    def test_the_same_place_is_listed_once(self):
        self.take()
        for library in (self.root / names.LIBRARY, self.root, self.out.parent):
            self.assertEqual(len(tool.scan_exports(self.root, library)["exports"]), 1, library)

    def test_a_folder_that_cannot_be_opened_does_not_stop_the_scan(self):
        self.take()
        with tempfile.TemporaryDirectory() as place:
            (Path(place) / "locked").mkdir()
            real = Path.iterdir

            def iterdir(path):
                if path.name == "locked":
                    raise PermissionError(5, "denied")
                return real(path)
            with mock.patch.object(Path, "iterdir", iterdir):
                self.assertEqual(len(tool.scan_exports(self.root, place)["exports"]), 1)


if __name__ == "__main__":
    unittest.main()
