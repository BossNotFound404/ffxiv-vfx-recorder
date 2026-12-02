"""Reproduce the 0.7.0 re-export and scan issues with the public API only.

Runs against 0.7.0 and 0.7.1 alike (no 0.7.1-only names), so the same script
gives the before/after results:

    python -X utf8 tools/graphics/fixtures/repro_070_issues.py

Prints one line per case: what was expected and what happened.
"""
import json
from pathlib import Path
import sys
import unittest
from unittest import mock

import export_fan_ae
from export_fan_ae import add_formats, export_paced, scan_exports
from test_fan_operations import FanOperationTests
from test_video_07 import Release07Tests
import hashlib
import video_layers


def snapshot(folder):
    return {p.relative_to(folder).as_posix(): hashlib.sha256(p.read_bytes()).hexdigest()
            for p in sorted(Path(folder).rglob("*")) if p.is_file()}


class Case(unittest.TestCase):
    width, height = 32, 18
    setUp = FanOperationTests.setUp
    write_index = FanOperationTests.write_index
    edge_tile = FanOperationTests.edge_tile
    write_frame = FanOperationTests.write_frame
    decode = FanOperationTests.decode
    make_paced = FanOperationTests.make_paced
    generic = Release07Tests.generic

    def runTest(self):
        pass


def fresh():
    case = Case()
    case.setUp()
    case.generic()
    out = case.root / "x-generic-AE"
    export_paced(case.index, out, formats=["exr", "h264"])
    return case, out


def overwrite_with_failure(rel_suffix):
    case, out = fresh()
    before = snapshot(out)
    original = export_fan_ae.move_with_retry

    def move(source, target, *a, **k):
        s, t = Path(source), Path(target)
        name = Path(rel_suffix).name
        staged = s.as_posix().endswith("/new/" + rel_suffix) or s.name == name + ".tmp"
        if staged and t.name == name and t.parent.name == "x-generic-AE" and "backup" not in str(s):
            raise PermissionError(5, "injected", str(s))
        return original(source, target, *a, **k)
    error = None
    with mock.patch.object(export_fan_ae, "move_with_retry", move):
        try:
            add_formats(case.index, out, ["exr", "h264"], overwrite=True)
        except Exception as exc:
            error = type(exc).__name__
    after = snapshot(out)
    lost = sorted({k.split("/")[0] for k in before} - {k.split("/")[0] for k in after})
    changed = sorted(k for k in before if k in after and before[k] != after[k])
    left = [p.name for p in case.root.iterdir() if p.name.startswith(".fan-reexport-")]
    ok = after == before
    print(f"[{'OK  ' if ok else 'FAIL'}] overwrite, injected failure moving new {rel_suffix}: error={error}; "
          f"lost={lost or '-'}; changed={len(changed)} files; leftover backup dirs={left or '-'}")
    case.doCleanups()
    return ok


def scan_case(name, damage):
    case, out = fresh()
    damage(out)
    formats = scan_exports(case.root)["exports"][0]["formats"]
    ok_expected = {"one-byte MP4": "h264", "truncated MP4": "h264", "missing add.mp4": "h264",
                   "EXR missing frame + misnamed file": "exr"}[name]
    ok = ok_expected not in formats
    print(f"[{'OK  ' if ok else 'FAIL'}] scan after {name}: formats reported present = {formats}")
    case.doCleanups()
    return ok


def main():
    results = [overwrite_with_failure(rel) for rel in ("01-multiply", "02-add", "sequence.json")]

    def cut(size):
        def damage(out):
            for layer in ("multiply", "add"):
                p = out / video_layers.video_paths("h264")[layer]
                data = p.read_bytes()
                p.write_bytes(data[:size(len(data))])
        return damage

    def misnamed(out):
        folder = out / "01-multiply"
        (folder / "multiply_000002 (1).exr").write_bytes((folder / "multiply_000001.exr").read_bytes())
        (folder / "multiply_000002.exr").unlink()

    results += [scan_case("one-byte MP4", cut(lambda n: 1)), scan_case("truncated MP4", cut(lambda n: n // 2)),
                scan_case("missing add.mp4", lambda out: (out / "03-video/add.mp4").unlink()),
                scan_case("EXR missing frame + misnamed file", misnamed)]
    print(f"{sum(results)}/{len(results)} cases behave as required")
    return 0 if all(results) else 1


if __name__ == "__main__":
    sys.exit(main())
