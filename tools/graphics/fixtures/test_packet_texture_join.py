from hashlib import sha256
import json
from pathlib import Path
import struct
import sys
from tempfile import TemporaryDirectory
import unittest

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
from packet_texture_join import review, scan_packet, write_new


def uints(*values):
    return struct.pack("<" + "I" * len(values), *values)


def packet(version, ordinal=7, first=0, view=28):
    header = bytearray(1176)
    struct.pack_into("<4sI", header, 0, b"TDP1", version)
    struct.pack_into("<8I", header, 20, ordinal, 2, 1, 0, 0, 2, 1, 0)
    descriptor = uints(2, 1, 2, 1, 28, 1, 0, 3, 0, 0x20000, 0)
    source = bytes((9, 3, 17, 255, 21, 43, 29, 250))
    mip = bytes((93, 85, 37, 12))
    # Empty IA and VS; a two-level color texture bound to PS t4.
    return (header + uints(0, 0, 0xffffffff, 0, 2, 4) + uints(view, 4, first, 2 - first, 0, 0)
            + descriptor + source + mip + uints(0xffffffff, 0xffffffff, 0))


class TextureJoin(unittest.TestCase):
    def setUp(self):
        temp = TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        self.root = Path(temp.name).resolve()
        self.manifest = self.root / "textures.json"
        self.report = self.root / "frame.json"
        self.file = self.root / "frame.json.draw-7.packet"
        self.asset = {"path": "vfx/fixture.avfx", "sha256": "0" * 64, "slots": []}
        self.native = {"status": "captured", "file": self.file.name}
        self.capture = dict(targetWidth=2, targetHeight=1, x=0, y=0, width=2, height=1, drawPacket=self.native)
        self.doc = {"api": "D3D11", "events": [{"sequence": 7, "pixelCapture": self.capture}]}
        self.append_slot(0, "vfx/a.atex")
        self.save()

    def append_slot(self, index, path, tail=None):
        base = sha256(bytes((17, 3, 9, 255, 29, 43, 21, 250))).hexdigest()
        tail = tail or sha256(bytes((37, 85, 93, 12))).hexdigest()
        texture = dict(width=2, height=1, levels=2, format=0x1450, storage="BGRA8", mips=[
            dict(level=0, width=2, height=1, bytes=8, sha256=base),
            dict(level=1, width=1, height=1, bytes=4, sha256=tail)])
        self.asset["slots"].append(dict(path=path, index=index, texture=texture))

    def save(self, version=1, first=0, view=28):
        raw = packet(version, first=first, view=view)
        self.file.write_bytes(raw)
        self.native["sha256"] = sha256(raw).hexdigest()
        self.report.write_text(json.dumps(self.doc), encoding="utf-8")
        self.manifest.write_text(json.dumps({"schema": "sqpack-avfx-texture-evidence-v1", "assets": [self.asset]}),
                                 encoding="utf-8")

    def result(self, ordinal=None):
        return review(self.manifest, self.report, ordinal)

    def test_versions_and_flat_and_partial_mips_do_not_hide_shared_paths(self):
        self.append_slot(1, "vfx/b.atex", "1" * 64)
        for version in (1, 2):
            self.save(version)
            result = self.result(7)
            self.assertEqual(result["status"], "matched")
            self.assertEqual(result["matchedBindings"], 1)
            self.assertEqual(result["matchingTexturePaths"], ["vfx/a.atex", "vfx/b.atex"])
            srv = result["packets"][0]["shaderResources"][0]
            self.assertEqual(srv["comparison"], "RGBA8_to_BGRA8")
            self.assertEqual([c["allStoredMipsMatch"] for c in srv["candidates"]], [True, False])
            self.save(version, first=1)
            self.assertEqual(self.result()["matchingTexturePaths"], ["vfx/a.atex"])

    def test_unavailable_or_no_match_are_distinct(self):
        self.asset["slots"][0]["texture"]["mips"][0]["sha256"] = "3" * 64
        self.save()
        self.assertEqual(self.result()["status"], "no_match")
        self.save(view=30)
        self.assertEqual(self.result()["status"], "unavailable")
        self.save(version=3)
        self.assertEqual(self.result()["status"], "unavailable")
        self.file.unlink()
        self.assertEqual(self.result()["status"], "unavailable")
        self.doc["events"] = [{"sequence": 7}]
        self.report.write_text(json.dumps(self.doc))
        self.assertEqual(self.result(7)["status"], "unavailable")

    def test_packet_tampering_cross_report_or_unsafe_pointer_fails(self):
        self.file.write_bytes(self.file.read_bytes() + b"x")
        with self.assertRaisesRegex(ValueError, "digest mismatch"):
            self.result()
        for name in ("other.json.draw-7.packet", "../frame.json.draw-7.packet"):
            self.native["file"] = name
            self.save()
            with self.assertRaisesRegex(ValueError, "filename differs"):
                self.result()
        self.native["file"] = self.file.name
        self.capture["width"] = 17
        self.save()
        with self.assertRaisesRegex(ValueError, "crop or draw ordinal"):
            self.result()

    def test_malformed_packet_is_not_a_negative_match(self):
        for raw in (packet(1)[:-3], packet(2) + b"?"):
            with self.assertRaises(ValueError):
                scan_packet(raw)

    def test_atomic_output_handles_deep_directories_and_preserves_existing_results(self):
        dest = self.root / ("p" * 86) / ("d" * 84) / ("r" * 81) / "new.json"
        write_new(dest, "first")
        with self.assertRaises(FileExistsError):
            write_new(dest, "wrong")
        from packet_texture_join import disk_path
        self.assertEqual(disk_path(dest).read_text(), "first")


if __name__ == "__main__":
    unittest.main()
