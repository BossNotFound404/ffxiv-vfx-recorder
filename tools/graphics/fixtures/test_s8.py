"""S8 (astra review of S6f-S7b): still export and comparator fixes."""
from pathlib import Path
import sys
import tempfile
import threading
import unittest

import numpy as np
from PIL import Image

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
sys.path.insert(0, str(Path(__file__).resolve().parent))
import compare_reference as cr  # noqa: E402
import reference_synth as rs  # noqa: E402
import still_export as still  # noqa: E402
from test_compare_reference import encode_fanref  # noqa: E402


class StillTests(unittest.TestCase):
    def test_chunked_solve_equals_one_piece(self):
        rng = np.random.default_rng(8)
        gain, emission = rng.random((37, 23, 3)) * 1.2, rng.random((37, 23, 3)) * (rng.random((37, 23, 1)) > 0.4)
        gain[::5] = 1
        emission[::5] = 0
        whole = still.solve(gain, emission, *still.BACKINGS["dark"])
        old = still.CHUNK
        try:
            still.CHUNK = 7
            pieces = still.solve(gain, emission, *still.BACKINGS["dark"])
        finally:
            still.CHUNK = old
        for a, b in zip(whole, pieces):
            np.testing.assert_array_equal(a, b)
        self.assertFalse(pieces[1][::5].any())   # rows without an effect stay transparent

    def test_concurrent_publish_never_replaces(self):
        folder = Path(tempfile.mkdtemp())
        # A separate image object per thread: one PIL image is not shared across threads.
        pictures = [Image.fromarray(np.full((4, 4, 4), v, np.uint8), "RGBA") for v in (10, 20, 30, 40) * 3]
        results, errors = [], []

        def run(image):
            try:
                results.append((image.getpixel((0, 0))[0], still.publish(image, folder, "s")))
            except Exception as e:   # pragma: no cover - reported below
                errors.append(e)
        threads = [threading.Thread(target=run, args=(p,)) for p in pictures]
        for t in threads:
            t.start()
        for t in threads:
            t.join()
        self.assertFalse(errors, errors)
        files = sorted(p.name for p in folder.iterdir())
        self.assertEqual(len(files), 4, files)   # one file per distinct picture, no leftovers
        for value, path in results:
            self.assertEqual(Image.open(path).getpixel((0, 0))[0], value)

    def test_shrunk_to_nothing_is_an_error(self):
        # A faint dot that the resize spreads below one level of opacity.
        gain, emission = np.ones((400, 400, 3), np.float32), np.zeros((400, 400, 3), np.float32)
        emission[200, 200] = 0.02
        colour, opacity = still.solve(gain, emission, *still.BACKINGS["dark"])
        self.assertTrue(still.quantize(colour, opacity)[..., 3].any())
        self.assertFalse(still.quantize(*still.shrink(colour, opacity, 16))[..., 3].any())


class ComparatorTests(unittest.TestCase):
    def test_missing_fields_count_the_stage_window_as_failed(self):
        frame = cr.IndexFrame(Path("."), {"index": 0, "present": 10, "file": "x"}, rs.W, rs.H, "rule_c")
        self.assertEqual((frame.stage_status, frame.stage_reason), ("write_failed", "stage_fields_missing"))
        plain = cr.IndexFrame(Path("."), {"index": 0, "present": 10, "file": "x"}, rs.W, rs.H, "none")
        self.assertEqual(plain.stage_status, "")

    def test_cache_key_includes_the_declaration(self):
        folder = Path(tempfile.mkdtemp())
        data = encode_fanref(*rs.clean()[0].interval, index=0, present=10)
        (folder / "a.fanref").write_bytes(data)
        row = {"index": 0, "present": 10, "referenceStatus": "captured", "referenceFile": "a.fanref", "file": "x",
               "referenceBytes": len(data), "referenceTiles": int.from_bytes(data[20:24], "little")}
        cr._CACHE.clear(); cr._ORDER.clear()
        cr.IndexFrame(folder, row, rs.W, rs.H).interval
        with self.assertRaises(cr.READ_ERRORS):   # cached under the first declaration only
            cr.IndexFrame(folder, {**row, "referenceBytes": len(data) + 1}, rs.W, rs.H).interval


if __name__ == "__main__":
    unittest.main()
