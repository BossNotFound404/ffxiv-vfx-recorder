"""Offline controls for the unconstrained per-channel affine RGB fit."""

import json
from pathlib import Path
from tempfile import TemporaryDirectory
import unittest

import numpy as np

from check_rgb_affine import check_controls


class TestRgbAffine(unittest.TestCase):
    def setUp(self):
        temp = TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        self.folder = Path(temp.name)
        self.shape = (5, 8, 4)
        y, x = np.indices(self.shape[:2])
        self.pattern = np.stack([(x % 4) / 8, (y + 1) / 8, (x + y) / 4, np.ones_like(x)], axis=-1)
        self.meta = {
            "status": "baseline_exact", "method": "isolated_packet_rgb_controls_v1",
            "stage": "single_draw_rt0_linear", "sequence": 5, "x": 1, "y": 0, "width": 8,
            "height": 5, "targetWidth": 10, "targetHeight": 5, "nativeAfterComparedBytes": 320,
            "backgroundAlpha": 1, "controls": ["black", "white", "gray", "pattern"],
        }

    def plane(self, name, pixels):
        path = self.folder / (name + ".rgba16f")
        np.asarray(pixels, dtype="<f2").tofile(path)
        return path

    def load(self, name):
        return np.fromfile(self.folder / (name + ".rgba16f"), dtype="<f2").reshape(self.shape)

    def bundle(self, effect):
        (self.folder / "result.json").write_text(json.dumps(self.meta), encoding="utf-8")
        for name, rgb in (("black", 0), ("white", 1), ("gray", .5)):
            before = np.full(self.shape, rgb, dtype=np.float64)
            before[..., 3] = 1
            self.plane(name, effect(before))
        self.plane("pattern-before", self.pattern)
        self.plane("pattern", effect(self.pattern))

    @staticmethod
    def affine(before):
        after = before.copy()
        after[..., :3] = before[..., :3] * [-0.25, 1.5, 0.75] + [0.375, 0.125, 5.0]
        after[..., 3] = before[..., 3] * .75
        return after

    def test_signed_hdr_affine_and_original_capture_match(self):
        self.bundle(self.affine)
        # This terrain tests the same fixed alpha, including signed and above-one input values.
        terrain = self.pattern.copy()
        terrain[..., :3] = terrain[..., :3] * 10 - 1.5
        self.plane("terrain-before", terrain)
        self.plane("terrain", self.affine(terrain))
        before = self.plane("captured-before", self.pattern)
        after = self.plane("captured-after", self.affine(self.pattern))
        self.plane("original", self.affine(self.pattern))
        coeffs = self.folder / "validated.npz"
        report = check_controls(self.folder, before, after, coeffs)
        self.assertEqual(report["status"], "fixed_alpha_rgb_match")
        self.assertEqual(report["originalEvidence"], "captured_after_matched")
        self.assertEqual(report["calibrationSupportPixels"], 40)
        self.assertEqual(report["plates"]["terrain"]["fixedAlpha"]["support"]["rgbChannelOutliers"], 0)
        with np.load(coeffs) as fit:
            np.testing.assert_array_equal(fit["multiply"][0, 0], [-.25, 1.5, .75])
            np.testing.assert_array_equal(fit["add"][0, 0], [.375, .125, 5])
            self.assertEqual(fit["destination_alpha"], 1)
        after.write_bytes(before.read_bytes())
        with self.assertRaisesRegex(ValueError, "differs"):
            check_controls(self.folder, before, after)

    def test_other_alpha_observations_do_not_qualify_or_veto_fixed_alpha(self):
        self.bundle(self.affine)
        terrain = self.pattern.copy()
        terrain[..., 3] = 0.5
        self.plane("terrain-before", terrain)
        self.plane("terrain", np.zeros(self.shape))
        self.plane("original", self.affine(self.pattern))
        report = check_controls(self.folder)
        self.assertEqual(report["status"], "fixed_alpha_rgb_match")
        self.assertEqual(report["originalEvidence"], "missing_before")
        self.assertEqual(report["plates"]["terrain"]["fixedAlpha"]["support"]["pixels"], 0)
        self.assertGreater(report["plates"]["terrain"]["otherAlpha"]["support"]["rgbChannelOutliers"], 0)
        changed_alpha = self.load("gray")
        changed_alpha[0, 0, 3] = .5
        self.plane("gray", changed_alpha)
        self.assertEqual(check_controls(self.folder)["status"], "incompatible_alpha_controls")

    def test_minimum_blend_is_not_affine_between_black_and_white(self):
        def minimum(before):
            after = before.copy()
            after[..., :3] = np.minimum(before[..., :3], [.25, .625, .375])
            return after

        self.bundle(minimum)
        coeffs = self.folder / "rejected.npz"
        report = check_controls(self.folder, coefficients=coeffs)
        self.assertEqual(report["status"], "outside_rgb_tolerance")
        self.assertGreater(report["plates"]["gray"]["fixedAlpha"]["support"]["maxErrorOverTolerance"], 10)
        self.assertFalse(coeffs.exists())

    def test_warp_passes_solid_colors_but_fails_independent_pattern(self):
        self.bundle(lambda before: np.roll(before, 1, axis=1))
        report = check_controls(self.folder)
        self.assertEqual(report["status"], "outside_rgb_tolerance")
        self.assertEqual(report["calibrationSupportPixels"], 0)
        self.assertEqual(report["plates"]["gray"]["fixedAlpha"]["allPixels"]["rgbChannelOutliers"], 0)
        self.assertGreater(report["plates"]["pattern"]["observedSupportPixelsOutsideCalibration"], 0)
        self.assertGreater(report["plates"]["pattern"]["fixedAlpha"]["support"]["rgbPixelOutliers"], 0)

    def test_no_supported_pattern_or_saturated_outputs(self):
        self.bundle(lambda before: before)
        self.assertEqual(check_controls(self.folder)["status"], "inconclusive_pattern_support")

        def saturated(before):
            after = before.copy()
            after[..., :3] = np.finfo(np.float16).max
            return after

        self.bundle(saturated)
        self.assertEqual(check_controls(self.folder)["status"], "inconclusive_fp16_limit")

    def test_nonfinite_truncated_or_missing_controls_are_rejected(self):
        self.bundle(self.affine)
        pattern = self.load("pattern")
        pattern[0, 0, 3] = np.nan
        path = self.plane("pattern", pattern)
        with self.assertRaisesRegex(ValueError, "nonfinite"):
            check_controls(self.folder)
        path.write_bytes(b"\0\0")
        with self.assertRaisesRegex(ValueError, "expected exactly"):
            check_controls(self.folder)
        path.unlink()
        with self.assertRaises(FileNotFoundError):
            check_controls(self.folder)

    def test_alpha_overridden_replay_method_is_unsupported(self):
        self.meta["method"] = "isolated_packet_alpha_one_v1"
        self.bundle(self.affine)
        with self.assertRaisesRegex(ValueError, "original-blend"):
            check_controls(self.folder)


if __name__ == "__main__":
    unittest.main()
