"""0.7 regressions: locked video encoder, independent formats, ffmpeg fallback and re-export."""
import json
from pathlib import Path
import subprocess
import unittest

import numpy as np

from export_fan_ae import add_formats, export_paced, scan_exports
from pack_fan_operations import GENERIC_SCHEMA, inspect_index
import raw_pack
from test_fan_operations import FanOperationTests
import video_layers

FFMPEG, _ = video_layers.find_ffmpeg()


def decode(path, w, h):
    run = subprocess.run([str(FFMPEG), "-v", "error", "-i", str(path), "-vf", "scale=in_color_matrix=bt709:in_range=tv",
                          "-f", "rawvideo", "-pix_fmt", "rgb48le", "-"], capture_output=True, check=True)
    return np.frombuffer(run.stdout, "<u2").reshape(-1, h, w, 3).astype(np.float32) / 65535


def config(folder):
    text = (folder / "导入通用特效序列.jsx").read_text(encoding="utf-8-sig")
    start = text.index("var cfg = ") + len("var cfg = ")
    return json.loads(text[start:text.index(";\n", start)])


class LockedEncoderTests(unittest.TestCase):
    def test_encoder_settings_are_the_tested_ones(self):
        # Changing any of these requires repeating the 0.7 side-by-side AE tests.
        self.assertEqual(video_layers.H264_ARGS, ("-c:v", "libx264", "-preset", "veryfast", "-crf", "14",
                                                  "-pix_fmt", "yuv420p", "-movflags", "+faststart"))
        self.assertEqual(video_layers.PRORES_ARGS, ("-c:v", "prores_ks", "-profile:v", "4", "-pix_fmt", "yuv444p10le"))
        self.assertEqual(video_layers.SCALE, "scale=out_color_matrix=bt709:out_range=tv")
        self.assertEqual(video_layers.TAGS, ("-colorspace", "bt709", "-color_primaries", "bt709", "-color_trc", "bt709"))
        self.assertEqual(video_layers.INPUT_PIX_FMT, "rgb48le")
        command = video_layers.encode_command("ffmpeg", "h264", 64, 32, 60, "o.mp4")
        self.assertEqual(command[command.index("-vf"):], ["-vf", video_layers.SCALE, *video_layers.H264_ARGS,
                                                          *video_layers.TAGS, "o.mp4"])
        self.assertEqual(command[command.index("-f"):command.index("-i") + 2],
                         ["-f", "rawvideo", "-pix_fmt", "rgb48le", "-s", "64x32", "-r", "60", "-i", "-"])

    def test_formats_are_validated_and_ordered(self):
        self.assertEqual(video_layers.parse_formats("prores, exr,h264"), ["exr", "h264", "prores"])
        for bad in ("", "png", "h264,h264"):
            with self.assertRaises(ValueError):
                video_layers.parse_formats(bad)

    def test_values_are_clipped_and_quantized_to_16_bit(self):
        data = np.frombuffer(video_layers.to_rgb48(np.array([[[-1.0, 0.5, 2.0]]], np.float16)), "<u2")
        self.assertEqual(data.tolist(), [0, 32768, 65535])

    def test_explicit_missing_ffmpeg_is_reported(self):
        path, reason = video_layers.find_ffmpeg("Z:/no/ffmpeg.exe")
        self.assertIsNone(path)
        self.assertIn("不可用", reason)


class MoveRetryTests(unittest.TestCase):
    def test_transient_permission_error_is_retried(self):
        from unittest import mock
        import pack_fan_operations
        calls = []

        def flaky(source, target):
            calls.append(source)
            if len(calls) < 3:
                raise PermissionError(5, "Access is denied")

        with mock.patch.object(pack_fan_operations.os, "rename", flaky):
            pack_fan_operations.move_with_retry("a", "b", delay=0)
        self.assertEqual(len(calls), 3)
        with mock.patch.object(pack_fan_operations.os, "rename", mock.Mock(side_effect=PermissionError(5, "x"))):
            with self.assertRaises(PermissionError):
                pack_fan_operations.move_with_retry("a", "b", attempts=2, delay=0)


@unittest.skipIf(FFMPEG is None, "ffmpeg is not installed")
class Release07Tests(unittest.TestCase):
    width, height = 32, 18  # 4:2:0 needs even dimensions
    setUp = FanOperationTests.setUp
    write_index = FanOperationTests.write_index
    edge_tile = FanOperationTests.edge_tile
    write_frame = FanOperationTests.write_frame
    decode = FanOperationTests.decode
    make_paced = FanOperationTests.make_paced

    def generic(self):
        self.make_paced()
        count = len(self.record["frames"])
        self.record.update(schema=GENERIC_SCHEMA, genericKeys=["0123456789abcdef"],
                           layerModel="affine_rgb_black_white_plates_gray_check", manualStopMode=True,
                           requestedFrames=count, requestedFrameCount=count, frameCount=count, stopReason="user",
                           missingRequestedFrames=0, autoStart=False, processId=12, sessionShot=1,
                           requestToken="fixture-07")
        for frame in self.record["frames"]:
            frame.update(genericDraws=frame["addDraws"], affineMismatch=False)
        self.record["matchedTarget"] = True
        self.write_index()

    def test_up_to_128_draws_are_accepted(self):
        self.generic()
        for count, accepted in ((17, True), (128, True), (129, False)):
            self.record["genericKeys"] = [f"{n:016x}" for n in range(1, count + 1)]
            self.write_index()
            if accepted:
                inspect_index(self.index)
            else:
                with self.assertRaises(ValueError):
                    inspect_index(self.index)

    def test_default_h264_and_prores_match_the_layers(self):
        self.generic()
        out = self.root / "x-generic-AE"
        report = export_paced(self.index, out, formats=["h264", "prores"])
        self.assertEqual(report["formats"], ["h264", "prores"])
        self.assertFalse((out / "01-multiply").exists())
        ticks = len(report["timelineSourceIndices"])
        for fmt, tolerance in (("prores", 0.004), ("h264", 0.03)):
            self.assertEqual(report["video"][fmt]["frames"], ticks)
            for layer, pick in (("multiply", 1), ("add", 0)):
                frames = decode(out / video_layers.video_paths(fmt)[layer], self.width, self.height)
                self.assertEqual(len(frames), ticks)
                for tick, source in enumerate(report["timelineSourceIndices"]):
                    emission, gain, _, _ = self.decode(source)
                    expected = np.clip((emission, gain)[pick].astype(np.float32), 0, 1)
                    self.assertLess(float(np.mean(np.abs(frames[tick] - expected))), tolerance, (fmt, layer, tick))
        cfg = config(out)
        self.assertIsNone(cfg["exr"])
        self.assertEqual(cfg["video"]["h264"], {"multiply": "03-video/multiply.mp4", "add": "03-video/add.mp4"})
        self.assertGreater(report["videoClippedPixels"]["addAbove1"], 0)  # the fixture emission is above 1
        self.assertIn("libx264", report["video"]["h264"]["encoder"])
        self.assertTrue((out / "导入说明.txt").read_text(encoding="utf-8-sig").count("正片叠底"))

    def test_without_ffmpeg_videos_are_skipped_and_exr_written(self):
        self.generic()
        out = self.root / "x-generic-AE"
        report = export_paced(self.index, out, formats=["h264"], ffmpeg_path=str(self.root / "missing.exe"))
        self.assertEqual(report["formats"], ["exr"])
        self.assertIn("未导出视频", report["videoSkipped"])
        self.assertEqual(len(list((out / "01-multiply").glob("*.exr"))), len(report["sourceFrames"]))
        self.assertFalse((out / "03-video").exists())

    def test_reexport_adds_formats_and_refuses_silent_overwrite(self):
        self.generic()
        out = self.root / "x-generic-AE"
        export_paced(self.index, out, formats=["h264"], raw_action="pack")
        self.assertTrue(raw_pack.pack_path(self.index).exists())
        rows = scan_exports(self.root)["exports"]
        self.assertEqual([(r["name"], r["formats"], r["raw"]) for r in rows], [("x-generic-AE", ["h264"], "packed")])
        summary = add_formats(self.index, out, ["exr"])
        self.assertEqual(summary["formats"], ["exr", "h264"])
        report = json.loads((out / "sequence.json").read_text(encoding="utf-8"))
        self.assertEqual((report["formats"], report["exrPrecision"], len(report["reexports"])), (["exr", "h264"], "half", 1))
        self.assertEqual(config(out)["exr"]["multiply"], "01-multiply/multiply_000001.exr")
        before = (out / "03-video/multiply.mp4").stat().st_mtime_ns
        with self.assertRaises(FileExistsError):
            add_formats(self.index, out, ["h264"])
        self.assertEqual((out / "03-video/multiply.mp4").stat().st_mtime_ns, before)
        add_formats(self.index, out, ["h264", "prores"], overwrite=True)
        self.assertEqual(scan_exports(self.root)["exports"][0]["formats"], ["exr", "h264", "prores"])
        self.assertFalse([p for p in self.root.iterdir() if p.name.startswith(".fan-reexport-")])

    def test_exr_export_carries_the_linear_light_template(self):
        from pack_fan_operations import EXR_TEMPLATE, EXR_TEMPLATE_IMAGE, exr_template_files
        if not exr_template_files():
            self.skipTest("the AE template has not been made in this checkout")
        self.generic()
        out = self.root / "x-generic-AE"
        export_paced(self.index, out, formats=["exr", "h264"])
        self.assertTrue((out / EXR_TEMPLATE).is_file() and (out / EXR_TEMPLATE_IMAGE).is_file())
        self.assertEqual(config(out)["exrTemplate"], EXR_TEMPLATE)
        export_paced(self.index, self.root / "video-only", formats=["h264"])
        self.assertFalse((self.root / "video-only" / "_ae").exists())
        self.assertIsNone(config(self.root / "video-only")["exrTemplate"])

    def test_scan_cli_writes_the_list_to_a_file(self):
        # The plugin keeps only the last 4096 characters of stdout; a real capture
        # folder lists far more, so the list must come back in a file (0.7.0-dev bug).
        import sys
        from unittest import mock
        import export_fan_ae
        self.generic()
        export_paced(self.index, self.root / ("x" * 120 + "-generic-AE"), formats=["h264"])
        target = self.root / "list.json"
        with mock.patch.object(sys, "argv", ["x", "--scan-exports", str(self.root), "--json-out", str(target)]):
            export_fan_ae.main()
        rows = json.loads(target.read_text(encoding="utf-8"))["exports"]
        self.assertEqual([r["formats"] for r in rows], [["h264"]])

    def test_reexport_is_refused_after_raw_data_was_deleted(self):
        self.generic()
        out = self.root / "x-generic-AE"
        export_paced(self.index, out, formats=["h264"], raw_action="delete")
        self.assertEqual(scan_exports(self.root)["exports"][0]["raw"], "deleted")
        with self.assertRaisesRegex(ValueError, "删除"):
            add_formats(self.index, out, ["exr"])


if __name__ == "__main__":
    unittest.main()
