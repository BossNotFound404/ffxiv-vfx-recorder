"""0.6 regressions: half/cropped EXR layers and the lossless raw frame archive."""
import hashlib
import json
from pathlib import Path
import shutil
import unittest
from tempfile import TemporaryDirectory

import numpy as np
import OpenEXR

from export_fan_ae import export_paced
from pack_fan_operations import export
import raw_pack
from test_fan_operations import FanOperationTests


def read_full(path, identity):
    """Expand an EXR's data window onto its display window, filling the neutral value."""
    with OpenEXR.File(str(path)) as image:
        header = image.header()
        (x0, y0), (x1, y1) = [tuple(map(int, v)) for v in header["dataWindow"]]
        (_, _), (w1, h1) = [tuple(map(int, v)) for v in header["displayWindow"]]
        pixels = image.channels()["RGB"].pixels.copy()
    full = np.full((h1 + 1, w1 + 1, 3), identity, pixels.dtype)
    full[y0:y1 + 1, x0:x1 + 1] = pixels
    return full, pixels.dtype


def raw_files(root, index):
    return {p.name: hashlib.sha256(p.read_bytes()).hexdigest() for p in root.glob(index.name + ".frame-*.fanop")}


class Release06Tests(unittest.TestCase):
    # Reuse the 0.5.2 fixture builders without rerunning the 0.5.2 tests here.
    width, height = FanOperationTests.width, FanOperationTests.height
    setUp = FanOperationTests.setUp
    write_index = FanOperationTests.write_index
    edge_tile = FanOperationTests.edge_tile
    write_frame = FanOperationTests.write_frame
    decode = FanOperationTests.decode
    make_paced = FanOperationTests.make_paced

    def test_default_layers_are_half_cropped_and_match_native_values(self):
        output = self.root / "export06"
        report = export(self.index, output, 10, crop=True)  # crop is opt-in since 0.6.1
        self.assertEqual((report["exrPrecision"], report["exrCrop"], report["coverageWritten"]), ("half", True, False))
        self.assertFalse((output / "coverage").exists())
        self.assertIn("exportSeconds", report["performance"])
        for i in range(1, 5):
            emission, gain, _, _ = self.decode(i - 1)
            add, dtype = read_full(output / "02-add" / f"add_{i:06}.exr", 0.0)
            self.assertEqual(dtype, np.float16)
            np.testing.assert_array_equal(add, emission.astype(np.float16))  # Add is exact
            mult, _ = read_full(output / "01-multiply" / f"multiply_{i:06}.exr", 1.0)
            np.testing.assert_array_equal(mult, gain.astype(np.float16))
            self.assertLessEqual(float(np.max(np.abs(mult.astype(np.float32) - gain))), 2.0 ** -11)
        windows = report["dataWindows"]["add"]
        self.assertEqual(windows[0], [0, 0, 0, 0])  # neutral frame stores one pixel
        self.assertLess(report["performance"]["storedPixelFraction"], 1.0)

    def test_old_and_new_export_from_the_same_raw_recording_agree(self):
        old = export(self.index, self.root / "old", 10, precision="full", crop=False, coverage=True)
        new = export(self.index, self.root / "new", 10)
        self.assertFalse(new["exrCrop"])  # 0.6.1 default: full-frame layers for AE
        self.assertEqual(old["sourceFrames"], new["sourceFrames"])
        for i in range(1, 5):
            for folder, prefix, identity, tolerance in (("01-multiply", "multiply", 1.0, 2.0 ** -11),
                                                        ("02-add", "add", 0.0, 0.0)):
                a, _ = read_full(self.root / "old" / folder / f"{prefix}_{i:06}.exr", identity)
                b, _ = read_full(self.root / "new" / folder / f"{prefix}_{i:06}.exr", identity)
                self.assertLessEqual(float(np.max(np.abs(a - b.astype(np.float32)))), tolerance)

    def test_pack_is_lossless_and_export_reads_the_archive(self):
        before = raw_files(self.root, self.index)
        reference = export(self.index, self.root / "before", 10)
        result = raw_pack.pack(self.index)
        self.assertEqual(result["frames"], 4)
        self.assertEqual(raw_files(self.root, self.index), {})
        after = export(self.index, self.root / "after", 10)
        self.assertEqual(reference["sourceFrames"], after["sourceFrames"])
        for name in ("01-multiply/multiply_000004.exr", "02-add/add_000004.exr"):
            self.assertEqual((self.root / "before" / name).read_bytes(), (self.root / "after" / name).read_bytes())
        raw_pack.unpack(self.index)
        self.assertEqual(raw_files(self.root, self.index), before)
        self.assertFalse(raw_pack.pack_path(self.index).exists())

    def test_interrupted_compression_leaves_originals_and_retries(self):
        before = raw_files(self.root, self.index)
        with self.assertRaises(KeyboardInterrupt):
            raw_pack.pack(self.index, workers=1, interrupt_after=2)
        self.assertEqual(raw_files(self.root, self.index), before)
        self.assertFalse(raw_pack.pack_path(self.index).exists())
        # A stale partial (e.g. power loss) is discarded on the next run.
        partial = raw_pack.pack_path(self.index).with_name(raw_pack.pack_path(self.index).name + ".partial")
        partial.write_bytes(b"FANPACK1 truncated")
        self.assertFalse(raw_pack.pack(self.index)["resumed"])
        self.assertFalse(partial.exists())

    def test_interruption_while_deleting_originals_resumes(self):
        saved = self.root / "saved"
        saved.mkdir()
        for p in self.root.glob(self.index.name + ".frame-*.fanop"):
            shutil.copy2(p, saved / p.name)
        raw_pack.pack(self.index)
        # Archive committed, but two originals were not yet deleted.
        for name in (f"{self.index.name}.frame-0.fanop", f"{self.index.name}.frame-3.fanop"):
            shutil.copy2(saved / name, self.root / name)
        export(self.index, self.root / "mixed", 10)  # mixed state stays exportable
        result = raw_pack.pack(self.index)
        self.assertTrue(result["resumed"])
        self.assertEqual(result["removedOriginals"], 2)

    def test_corrupted_archive_is_rejected_not_silently_read(self):
        raw_pack.pack(self.index)
        archive = raw_pack.pack_path(self.index)
        table = raw_pack._read_table(archive)
        entry = max(table["frames"], key=lambda e: e["length"])
        data = bytearray(archive.read_bytes())
        data[entry["offset"] + entry["length"] // 2] ^= 0xFF
        archive.write_bytes(bytes(data))
        raw_pack._cached_table.cache_clear()
        with self.assertRaises(Exception):
            export(self.index, self.root / "corrupt", 10)

    def test_original_differing_from_archive_blocks_resume(self):
        saved = (self.root / f"{self.index.name}.frame-3.fanop").read_bytes()
        raw_pack.pack(self.index)
        bad = bytearray(saved)
        bad[-1] ^= 1
        (self.root / f"{self.index.name}.frame-3.fanop").write_bytes(bytes(bad))
        with self.assertRaisesRegex(ValueError, "differs"):
            raw_pack.pack(self.index)
        self.assertTrue((self.root / f"{self.index.name}.frame-3.fanop").exists())

    def paced(self):
        self.make_paced()
        self.record.update(processId=12, sessionShot=1, requestToken="fixture-06")
        self.write_index()

    def test_delete_after_export_keeps_index_and_explains_reexport(self):
        self.paced()
        output = self.root / "paced"
        result = export_paced(self.index, output, raw_action="delete")
        self.assertTrue(result["rawArchive"]["deleted"])
        self.assertEqual(raw_files(self.root, self.index), {})
        self.assertTrue(self.index.exists() and raw_pack.deleted_marker(self.index).exists())
        self.assertEqual(json.loads((output / "sequence.json").read_text(encoding="utf-8"))["rawArchive"]["frames"], 4)
        with self.assertRaisesRegex(raw_pack.RawDataDeleted, "删除"):
            export_paced(self.index, self.root / "again")

    def test_pack_after_paced_export_and_compact_folder(self):
        self.paced()
        result = export_paced(self.index, self.root / "paced", raw_action="pack")
        self.assertEqual(result["rawArchive"]["frames"], 4)
        self.assertTrue(raw_pack.pack_path(self.index).exists())
        export_paced(self.index, self.root / "paced-again")  # re-export from the archive
        raw_pack.unpack(self.index)
        summary = raw_pack.compact_folder(self.root, log=lambda *_: None)
        self.assertEqual((summary["packed"], summary["errors"]), (1, []))
        self.assertEqual(raw_pack.compact_folder(self.root, log=lambda *_: None)["packed"], 0)


class ProgressFileTests(unittest.TestCase):
    def test_progress_write_failure_never_raises(self):
        from export_fan_ae import ProgressFile
        with TemporaryDirectory() as work:
            # A target whose parent does not exist stands in for a locked file.
            progress = ProgressFile(Path(work) / "missing" / "p.json")
            progress("compress", 1, 2, force=True)
            progress.close()
            ok = ProgressFile(Path(work) / "p.json")
            ok("export", 2, 2)
            self.assertEqual(json.loads((Path(work) / "p.json").read_text())["done"], 2)
            ok.close()
            self.assertFalse((Path(work) / "p.json").exists())


# Keep the 0.5.2 suite from being collected a second time through this module.
del FanOperationTests

if __name__ == "__main__":
    unittest.main()
