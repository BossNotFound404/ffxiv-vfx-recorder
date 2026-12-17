"""S10: what the library page reads from a scan."""
import json
from pathlib import Path
import sys
import unittest

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
sys.path.insert(0, str(Path(__file__).resolve().parent))
import export_fan_ae as tool  # noqa: E402
import recording_name as names  # noqa: E402
import test_s9  # noqa: E402

NAME = test_s9.NAME


class ScanTests(unittest.TestCase):
    width, height = 32, 18
    _base = test_s9.LibraryTests
    setUp, generic, label, library = _base.setUp, _base.generic, _base.label, _base.library
    write_index, edge_tile, write_frame, decode, make_paced = (
        _base.write_index, _base.edge_tile, _base.write_frame, _base.decode, _base.make_paced)

    def rows(self):
        return {row["name"]: row for row in tool.scan_exports(self.root)["exports"]}

    def test_a_library_row_has_its_group_picture_and_length(self):
        report = self.library(formats=["exr"], preview=True)
        row = self.rows()[NAME]
        self.assertEqual(row["group"], "绝伊甸")
        self.assertEqual(Path(row["preview"]), self.out / report["preview"]["file"])
        self.assertAlmostEqual(row["seconds"], len(report["timelineSourceIndices"]) / report["outputFps"], places=2)
        self.assertEqual((row["presetName"], row["recordedAt"]), ("绝命战士-蓝扇形", "2026-12-16T00:29:00+09:00"))

    def test_rows_outside_or_directly_in_the_library(self):
        self.library(formats=["exr"])
        loose = self.root / names.LIBRARY / "直接放在素材库"
        self.out.rename(loose)
        old = self.root / "x-generic-AE"
        tool.export_paced(self.index, old, formats=["exr"])
        rows = self.rows()
        self.assertEqual((rows["直接放在素材库"]["group"], rows["x-generic-AE"]["group"]), ("", None))
        self.assertIsNone(rows["x-generic-AE"]["preview"])

    def test_a_missing_or_foreign_picture_is_not_offered(self):
        report = self.library(formats=["exr"], preview=True)
        (self.out / report["preview"]["file"]).unlink()
        self.assertIsNone(self.rows()[NAME]["preview"])
        manifest = json.loads((self.out / "sequence.json").read_bytes())
        manifest["preview"]["file"] = "../elsewhere.png"
        (self.out / "sequence.json").write_text(json.dumps(manifest), encoding="utf-8")
        self.assertIsNone(self.rows()[NAME]["preview"])


if __name__ == "__main__":
    unittest.main()
