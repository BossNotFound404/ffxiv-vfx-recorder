"""Deleting takes and a library somewhere else. The recycle bin itself is stood in for."""
import json
import os
from pathlib import Path
import shutil
import sys
import tempfile
import unittest
from unittest import mock

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
sys.path.insert(0, str(Path(__file__).resolve().parent))
import export_fan_ae as tool  # noqa: E402
import raw_pack  # noqa: E402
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
        (self.root / "draws-4-1-shot-5-review" / "review-scrub-1-0f.png").write_bytes(b"x")
        self.others = [self.root / n for n in ("draws-4-1-shot-55.json", "draws-4-1-shot-55.json.fanpack", "draws-14-1-shot-5.json", "notes.txt")]
        for path in self.others:
            path.write_bytes(b"other")

    def seen(self, library=None):
        """What the plugin sends back for each take it has listed."""
        return {row["folder"]: {"folder": row["folder"], "token": row["token"]} for row in tool.scan_exports(self.root, library)["exports"]}

    def remove(self, folders, recycle=None, problem=None, library=None, seen=None):
        def away(paths):
            for path in paths:
                shutil.rmtree(path) if path.is_dir() else path.unlink()
        with mock.patch.object(take_removal, "recycle", recycle or away), \
                mock.patch.object(take_removal, "bin_problem", lambda *_: problem):
            seen = seen or self.seen(library)
            return take_removal.remove(tool.scan_exports(self.root, library)["exports"],
                                       [seen.get(str(f), {"folder": str(f), "token": None}) for f in folders], self.root, log=lambda *_: None)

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

    # Found by the review before the release: each of these deleted what it should not have.
    def another(self, folder, token):
        """A copy of the export in ``folder`` that belongs to another recording."""
        shutil.copytree(self.out, folder)
        manifest = json.loads((folder / "sequence.json").read_bytes())
        manifest.update(requestToken=token, nativeIndexFile="draws-4-1-shot-6.json", nativeIndexSha256="0" * 64)
        (folder / "sequence.json").write_text(json.dumps(manifest), encoding="utf-8")

    def test_a_folder_that_now_holds_another_take_is_kept(self):
        self.take()
        seen, kept = self.seen(), self.out.with_name("kept")
        self.out.rename(kept)
        self.out, wanted = kept, self.out
        self.another(wanted, "another-take")
        before = self.files()
        result = self.remove([wanted], seen=seen)
        self.assertEqual((result["removed"], result["failed"]), (0, 1))
        self.assertIn("另一条", result["errors"][0])
        self.assertEqual(self.files(), before)

    def test_a_take_with_others_inside_is_kept(self):
        self.take()
        self.another(self.out / "group" / "inner", "inner-take")
        before = self.files()
        result = self.remove([self.out], library=self.out)
        self.assertEqual((result["removed"], result["failed"]), (0, 1))
        self.assertIn("里面还有别的录制", result["errors"][0])
        self.assertEqual(self.files(), before)

    def test_only_the_raw_data_in_the_capture_folder_goes(self):
        self.take()
        with tempfile.TemporaryDirectory() as place:
            moved = Path(place) / "Library" / "group" / self.out.name
            shutil.copytree(self.out, moved)
            shutil.rmtree(self.out)
            copies = [Path(shutil.copy2(p, place)) for p in self.root.glob("draws-4-1-shot-5.json*")]
            row = tool.scan_exports(self.root, moved.parents[1])["exports"][0]
            result = self.remove([moved], library=moved.parents[1])
            self.assertEqual((result["removed"], result["bytes"]), (1, row["bytes"]))
            self.assertTrue(copies and all(p.is_file() for p in copies))
        self.assertEqual(list(self.root.glob("draws-4-1-shot-5[.-]*")), [])

    def test_raw_data_that_cannot_be_told_apart_stays(self):
        self.take()
        self.index.unlink()
        for marker in (None, "{broken", "[]"):
            if marker:
                Path(str(self.index) + ".raw-deleted.json").write_text(marker, encoding="utf-8")
            before = self.files()
            self.assertIn("对不上", self.remove([self.out])["errors"][0])
            self.assertEqual(self.files(), before)
        for path in self.root.glob("draws-4-1-shot-5[.-]*"):
            shutil.rmtree(path) if path.is_dir() else path.unlink()
        self.assertEqual(self.remove([self.out])["removed"], 1)   # nothing left that could be another's

    def test_files_of_the_users_own_stay(self):
        self.take()
        review = self.root / "draws-4-1-shot-5-review"
        mine = [self.root / (self.index.name + rest) for rest in (".我的备份.zip", ".bak", ".frame-0.mp4", ".swapchain.rgba8.png")] + [review / "工程.aep"]
        for path in mine:
            path.write_bytes(b"mine")
        self.assertEqual(self.remove([self.out])["removed"], 1)
        self.assertEqual({p for p in self.root.glob("draws-4-1-shot-5[.-]*")}, {*mine[:-1], review})
        self.assertEqual(list(review.iterdir()), [mine[-1]])

    def test_every_kind_of_file_the_recorder_writes_is_its_own(self):
        for rest in ("", ".arm", ".ready.json", ".recording.json", ".waiting.json", ".trigger.json", ".closed", ".label.json", ".label.json.tmp",
                     ".shot.json", ".fanpack", ".fanpack.partial", ".raw-deleted.json", ".progress.json", ".swapchain.rgba16f", ".part.4242",
                     ".frame-12.fanop", ".frame-0.fanref", ".frame-0.fanstage", ".frame-0.fanop.partial", ".frame-3.json", ".frame-3.json.rt0tiles",
                     ".draw-422.before.rgba16f", ".draw-422.after.rgba16f", ".draw-422.post.d24s8", ".draw-422.packet", ".draw-422.stencil.packet"):
            self.assertTrue(take_removal.OWN.fullmatch(rest), rest)

    def test_nothing_goes_while_another_program_works_on_it(self):
        self.take()
        locks = [self.out.with_name(f".{self.out.name}.reexport.lock"), Path(str(self.index) + ".raw-lock")]
        before = self.files()
        for lock in locks:
            with raw_pack.exclusive(lock, "x"):
                result = self.remove([self.out])
                self.assertEqual((result["removed"], result["failed"]), (0, 1))
                self.assertIn("另一个程序", result["errors"][0])
        self.assertEqual(self.files(), before)
        held = []

        def recycle(paths):
            for lock in locks:
                with self.assertRaises(raw_pack.RawDataBusy), raw_pack.exclusive(lock, "x"):
                    pass
            held.append(paths)
        self.remove([self.out], recycle=recycle)
        self.assertTrue(held)
        self.assertFalse(any(lock.exists() for lock in locks))

    def test_a_capture_folder_that_cannot_be_read_keeps_all(self):
        self.take()
        rows, seen, before, real = tool.scan_exports(self.root)["exports"], self.seen(), self.files(), os.scandir

        def scandir(path="."):
            if Path(path) == self.root:
                raise PermissionError(5, "denied")
            return real(path)
        with mock.patch.object(os, "scandir", scandir), mock.patch.object(take_removal, "recycle", shutil.rmtree), \
                mock.patch.object(take_removal, "bin_problem", lambda *_: None):
            result = take_removal.remove(rows, [seen[str(self.out)]], self.root, log=lambda *_: None)
        self.assertEqual((result["removed"], result["failed"]), (0, 1))
        self.assertIn("采集目录", result["errors"][0])
        self.assertEqual(self.files(), before)


if __name__ == "__main__":
    unittest.main()
