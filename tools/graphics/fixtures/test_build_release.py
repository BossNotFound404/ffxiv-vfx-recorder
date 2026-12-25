"""The exporters of a release share one folder and one Python runtime (0.8.1)."""
import io
from pathlib import Path
import sys
import tempfile
import unittest
import zipfile

sys.path.insert(0, str(Path(__file__).resolve().parents[2]))
import build_release


def library(names):
    data = io.BytesIO()
    with zipfile.ZipFile(data, "w") as z:
        for name in names:
            z.writestr(name, "code of " + name)
    return data.getvalue()


class SharedTools(unittest.TestCase):
    def setUp(self):
        temp = tempfile.TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        self.root = Path(temp.name)

    def worker(self, name, **files):
        for path, data in {"_internal/python311.dll": b"runtime", name + ".exe": name.encode(), **files}.items():
            target = self.root / name / path
            target.parent.mkdir(parents=True, exist_ok=True)
            target.write_bytes(data)
        return self.root / name

    def test_what_is_the_same_is_kept_once(self):
        a = self.worker("A", **{"_internal/a.jsx": b"a", "_internal/base_library.zip": library(["x", "y"])})
        b = self.worker("B", **{"_internal/b.jsx": b"b", "_internal/base_library.zip": library(["y", "x"])})
        build_release.share_runtime([a, b], self.root / "Tools")
        found = {p.relative_to(self.root / "Tools").as_posix(): p.read_bytes() for p in (self.root / "Tools").rglob("*") if p.is_file()}
        self.assertEqual(found.pop("_internal/base_library.zip"), library(["x", "y"]))
        self.assertEqual(found, {"A.exe": b"A", "B.exe": b"B", "_internal/python311.dll": b"runtime", "_internal/a.jsx": b"a", "_internal/b.jsx": b"b"})

    def test_two_different_files_of_one_name_stop_the_release(self):
        a = self.worker("A")
        for changed in ({"_internal/python311.dll": b"another"}, {"_internal/base_library.zip": library(["x", "z"])}):
            with self.subTest(changed=list(changed)):
                first = self.worker("C", **{"_internal/base_library.zip": library(["x", "y"])})
                with self.assertRaisesRegex(ValueError, "not the same"):
                    build_release.share_runtime([a, first, self.worker("D" + str(len(changed)), **changed)], self.root / ("T" + next(iter(changed))[-3:]))


if __name__ == "__main__":
    unittest.main()
