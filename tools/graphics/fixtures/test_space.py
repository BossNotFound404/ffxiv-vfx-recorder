"""Cleaning up a capture folder: only what no export needs, and never half a recording."""
import json
import os
from pathlib import Path
import subprocess
import sys
import tempfile
import time
import unittest
from unittest import mock

import export_fan_ae
import raw_pack
import space
from test_data_safety_r9f import Recording

LONG_AGO = time.time() - 7 * 86400


class DiagnosticTests(Recording):
    def with_reference(self):
        """A packed recording, named as the recorder does, whose archive holds reference pictures."""
        self.generic()
        name = "draws-4-1-shot-9.json"
        record = json.loads(self.index.read_bytes())
        for i, frame in enumerate(record["frames"]):
            (self.root / frame["file"]).rename(self.root / f"{name}.frame-{i}.fanop")
            frame["file"] = f"{name}.frame-{i}.fanop"
            for key, kind in (("reference", "fanref"), ("stage", "fanstage")):
                if i % 2 == 0:
                    data = kind.encode().ljust(32, b"\0") + os.urandom(3000)
                    (self.root / f"{name}.frame-{i}.{kind}").write_bytes(data)
                    frame.update({key + "File": f"{name}.frame-{i}.{kind}", key + "Bytes": len(data)})
        self.index.unlink()
        self.index = self.root / name
        self.index.write_text(json.dumps(record), encoding="utf-8")
        frames = self.raw()
        raw_pack.pack(self.index)
        return frames, raw_pack.pack_path(self.index)

    def export(self, name):
        out = self.root / name
        export_fan_ae.export_paced(self.index, out)
        return {p.name: p.read_bytes() for p in out.rglob("*.exr")}

    def test_exports_are_the_same_without_the_reference_pictures(self):
        frames, archive = self.with_reference()
        index, before = self.index.read_bytes(), self.export("before")
        size, extra = archive.stat().st_size, raw_pack.diagnostic_bytes(archive)
        self.assertEqual(space.scan(self.root)["diagnostics"], {"count": 1, "bytes": extra})
        result = space.clean(self.root, ["diagnostics"], log=lambda *_: None)
        self.assertEqual((result["diagnostics"], result["failed"], result["freedBytes"]), (1, 0, size - archive.stat().st_size))
        self.assertGreater(result["freedBytes"], extra * 0.95)
        self.assertEqual(self.index.read_bytes(), index)
        self.assert_intact(frames)
        self.assertTrue(before)
        self.assertEqual(self.export("after"), before)
        self.assertEqual(space.scan(self.root)["diagnostics"], {"count": 0, "bytes": 0})
        self.assertEqual(space.clean(self.root, ["diagnostics"], log=lambda *_: None)["freedBytes"], 0)

    def test_afterwards_packing_deleting_and_unpacking_say_what_is_true(self):
        frames, archive = self.with_reference()
        raw_pack.drop_diagnostics(self.index)
        self.assertTrue(raw_pack.pack(self.index)["resumed"])
        with self.assertRaisesRegex(ValueError, "已经清理"):
            raw_pack.unpack(self.index)
        self.assert_intact(frames)
        self.assertFalse(list(self.root.glob("*.frame-*")))
        with self.assertRaises(ValueError):
            raw_pack.frame_bytes(self.root / (self.index.name + ".frame-0.fanref"))
        raw_pack.delete_raw(self.index)
        self.assertFalse(archive.exists())

    def test_an_interruption_or_a_damaged_archive_leaves_the_old_one(self):
        frames, archive = self.with_reference()
        whole = archive.read_bytes()
        for target in ("os.replace", "raw_pack._verify_archive"):
            with mock.patch(target, side_effect=KeyboardInterrupt), self.assertRaises(KeyboardInterrupt):
                raw_pack.drop_diagnostics(self.index)
            self.assertEqual(archive.read_bytes(), whole)
            self.assertEqual(list(self.root.glob("*.partial")), [])
        # Killed by the stop button: the unfinished copy stays, is counted, and goes with the next run.
        partial = archive.with_name(archive.name + ".partial")
        partial.write_bytes(b"half")
        self.assert_intact(frames)
        broken = bytearray(whole)
        entry = next(e for e in raw_pack._read_table(archive)["frames"] if e["file"].endswith(".fanop"))
        broken[entry["offset"] + entry["length"] // 2] ^= 0xFF
        archive.write_bytes(broken)
        result = space.clean(self.root, ["diagnostics"], log=lambda *_: None)
        self.assertEqual((result["failed"], result["diagnostics"]), (1, 0))
        self.assertEqual(archive.read_bytes(), broken)
        self.assertFalse(partial.exists())

    def test_a_recording_that_is_not_fully_packed_is_left_alone(self):
        _, archive = self.with_reference()
        whole = archive.read_bytes()
        name = self.index.name + ".frame-0.fanop"
        (self.root / name).write_bytes(raw_pack.frame_bytes(self.root / name))
        self.assertEqual(space.clean(self.root, ["diagnostics"], log=lambda *_: None)["failed"], 1)
        self.assertEqual(archive.read_bytes(), whole)

    def test_the_command_line_reports_and_cleans(self):
        frames, _ = self.with_reference()

        def run(*args):
            done = subprocess.run([sys.executable, "-X", "utf8", export_fan_ae.__file__, *map(str, args)],
                                  capture_output=True, text=True, encoding="utf-8", timeout=60)
            return done.returncode, done.stdout, done.stderr
        code, out, _ = run("--scan-space", self.root)
        self.assertEqual((code, json.loads(out)["diagnostics"]["count"]), (0, 1))
        self.assertEqual(run("--clean-space", self.root)[0], 1)
        self.assertEqual(run("--clean-space", self.root, "--what", "recordings")[0], 1)
        self.assertEqual(json.loads(run("--scan-space", self.root)[1])["diagnostics"]["count"], 1)
        code, out, _ = run("--clean-space", self.root, "--what", "verification,diagnostics")
        self.assertEqual((code, json.loads(out.splitlines()[-1])["diagnostics"]), (0, 1))
        self.assert_intact(frames)


class VerificationTests(unittest.TestCase):
    def setUp(self):
        holder = tempfile.TemporaryDirectory()
        self.addCleanup(holder.cleanup)
        self.root = Path(holder.name)
        ended = subprocess.Popen([sys.executable, "-c", ""])
        ended.wait()
        self.pid = ended.pid

    def frame(self, name, head='{"api":"D3D11","captureMode":"manual",', when=LONG_AGO, parts=("", ".arm", ".ready.json", ".swapchain.rgba8")):
        for rest in parts:
            path = self.root / (name + rest)
            path.write_text(head + '"x":1}' if rest == "" else "x" * 100, encoding="utf-8")
            os.utime(path, (when, when))

    def test_only_frames_of_ended_games_go(self):
        gone = [f"draws-{self.pid}-55.json", f"draws-{self.pid}-55-shot-2.json"]
        for name in gone:
            self.frame(name)
        kept = {
            "running": lambda n: self.frame(f"draws-{os.getpid()}-55-shot-{n}.json"),
            "just made": lambda n: self.frame(f"draws-{self.pid}-55-shot-{n}.json", when=time.time()),
            "recording": lambda n: self.frame(f"draws-{self.pid}-55-shot-{n}.json", '{"schema":"generic-native-operation-sequence-v1","captureMode":"manual",'),
            "named take": lambda n: self.frame(f"draws-{self.pid}-55-shot-{n}.json", parts=("", ".label.json")),
            "payloads": lambda n: self.frame(f"draws-{self.pid}-55-shot-{n}.json", parts=("", ".frame-0.fanop")),
            "no report": lambda n: self.frame(f"draws-{self.pid}-55-shot-{n}.json", parts=(".arm", ".swapchain.rgba8")),
            "unknown content": lambda n: self.frame(f"draws-{self.pid}-55-shot-{n}.json", '{"note":"mine",'),
            "reviewed": lambda n: (self.frame(f"draws-{self.pid}-55-shot-{n}.json"), (self.root / f"draws-{self.pid}-55-shot-{n}-review").mkdir()),
            "other": lambda n: (self.root / "notes.json").write_text("{}"),
            "folder": lambda n: (self.root / "素材库").mkdir(),
        }
        for number, make in enumerate(kept.values(), 10):
            make(number)
        before = {p.name for p in self.root.iterdir()}
        found = space.scan(self.root)["verification"]
        self.assertEqual(found["count"], 2)
        size = sum(p.stat().st_size for name in gone for p in self.root.glob(name + "*"))
        self.assertEqual(found["bytes"], size)
        result = space.clean(self.root, ["verification"], log=lambda *_: None)
        self.assertEqual((result["verification"], result["freedBytes"], result["failed"]), (2, size, 0))
        self.assertEqual(before - {p.name for p in self.root.iterdir()}, {n + r for n in gone for r in ("", ".arm", ".ready.json", ".swapchain.rgba8")})

    def test_a_frame_in_use_is_reported_and_can_go_later(self):
        name = f"draws-{self.pid}-55.json"
        self.frame(name)
        with (self.root / (name + ".arm")).open("rb"):
            result = space.clean(self.root, ["verification"], log=lambda *_: None)
        self.assertEqual((result["verification"], result["failed"]), (0, 1))
        self.assertTrue((self.root / name).exists())
        self.assertEqual(space.clean(self.root, ["verification"], log=lambda *_: None)["verification"], 1)
        self.assertEqual(list(self.root.iterdir()), [])


if __name__ == "__main__":
    unittest.main()
