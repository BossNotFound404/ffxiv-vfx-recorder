"""Measure a draw's per-channel affine RGB fit on independently rendered linear FP16 controls."""

import argparse
from hashlib import sha256
import json
from pathlib import Path

import numpy as np


METHOD = "isolated_packet_rgb_controls_v1"
STAGE = "single_draw_rt0_linear"
MAX_PIXELS = 4096 * 4096
FLOAT32_ALLOWANCE = 2 * np.finfo(np.float32).eps
FP16_LIMIT = np.finfo(np.float16).max


def read_metadata(path):
    with path.open("rb") as source:
        raw = source.read(16_385)
    if len(raw) > 16_384:
        raise ValueError("Control metadata exceeds 16 KiB.")
    meta = json.loads(raw)
    if (not isinstance(meta, dict) or meta.get("status") != "baseline_exact"
            or meta.get("method") != METHOD or meta.get("stage") != STAGE):
        raise ValueError("Expected a baseline-exact original-blend, linear RT0 RGB control bundle.")
    width, height, x, y, target_width, target_height = (
        meta.get(key) for key in ("width", "height", "x", "y", "targetWidth", "targetHeight"))
    if (any(type(value) is not int for value in (width, height, x, y, target_width, target_height))
            or not (0 < width <= target_width <= 16_384 and 0 < height <= target_height <= 16_384
                    and 0 <= x <= target_width - width and 0 <= y <= target_height - height
                    and width * height <= MAX_PIXELS)
            or meta.get("nativeAfterComparedBytes") != width * height * 8):
        raise ValueError("Invalid control crop, target extent or native replay comparison byte count.")
    alpha = meta.get("backgroundAlpha")
    if type(alpha) not in (int, float) or not 0 <= alpha <= 1 or float(np.float16(alpha)) != alpha:
        raise ValueError("Expected a finite, representable FP16 clear alpha in [0, 1].")
    controls = meta.get("controls")
    if (not isinstance(controls, list) or any(not isinstance(name, str) for name in controls)
            or not {"black", "white", "gray", "pattern"} <= set(controls)):
        raise ValueError("Missing black, white, gray or RGB pattern control metadata.")
    return meta, (height, width, 4), sha256(raw).hexdigest()


def half_spacing(values):
    """Largest adjacent FP16 step, using the finite-side step at the FP16 limits."""
    with np.errstate(over="ignore", under="ignore"):
        lo = np.nextafter(values, np.float16(-np.inf)).astype(np.float64)
        hi = np.nextafter(values, np.float16(np.inf)).astype(np.float64)
    low_gap = values - lo
    high_gap = hi - values
    return np.maximum(np.where(np.isfinite(low_gap), low_gap, high_gap),
                      np.where(np.isfinite(high_gap), high_gap, low_gap))


class Metrics:
    def __init__(self):
        self.pixels = 0
        self.abs_sum = 0.0
        self.max_abs = 0.0
        self.max_tolerance = 0.0
        self.max_ratio = 0.0
        self.channel_outliers = 0
        self.pixel_outliers = 0
        self.nearest_outliers = 0
        self.limit_channels = 0

    def add(self, mask, error, tolerance, nearest, at_limit):
        count = int(np.count_nonzero(mask))
        if count == 0:
            return
        observed, allowed = error[mask], tolerance[mask]
        outside = observed > allowed
        self.pixels += count
        self.abs_sum += float(observed.sum())
        self.max_abs = max(self.max_abs, float(observed.max()))
        self.max_tolerance = max(self.max_tolerance, float(allowed.max()))
        self.max_ratio = max(self.max_ratio, float((observed / allowed).max()))
        self.channel_outliers += int(np.count_nonzero(outside))
        self.pixel_outliers += int(np.count_nonzero(np.any(outside, axis=1)))
        self.nearest_outliers += int(np.count_nonzero(observed > nearest[mask]))
        self.limit_channels += int(np.count_nonzero(at_limit[mask]))

    def report(self):
        return {
            "pixels": self.pixels,
            "maxAbsError": self.max_abs if self.pixels else None,
            "meanAbsError": self.abs_sum / (self.pixels * 3) if self.pixels else None,
            "maxChannelTolerance": self.max_tolerance if self.pixels else None,
            "maxErrorOverTolerance": self.max_ratio if self.pixels else None,
            "rgbChannelOutliers": self.channel_outliers,
            "rgbPixelOutliers": self.pixel_outliers,
            "rgbChannelsOutsideNearestRoundingBudget": self.nearest_outliers,
            "rgbChannelsAtFp16LimitInBlackWhiteOrObserved": self.limit_channels,
        }


def compare_plate(black, white, calibration_support, before, after, alpha):
    results = {name: (Metrics(), Metrics()) for name in ("fixedAlpha", "otherAlpha")}
    alpha_differences = 0
    new_support = 0
    patterned_support = 0
    for start in range(0, black.shape[0], 64):
        rows = slice(start, start + 64)
        b, w, measured = (image[rows, ..., :3] for image in (black, white, after))
        if isinstance(before, tuple):
            dest = np.asarray(before[:3], dtype=np.float64)
            fixed = np.full(b.shape[:2], before[3] == alpha)
        else:
            dest = before[rows, ..., :3].astype(np.float64)
            fixed = before[rows, ..., 3] == alpha
        # Evaluating M*D+A as (1-D)*B+D*W keeps the two endpoint uncertainties explicit.
        black_term, white_term = (1 - dest) * b, dest * w
        error = np.abs(black_term + white_term - measured)
        storage_budget = abs(1 - dest) * half_spacing(b) + abs(dest) * half_spacing(w) + half_spacing(measured)
        arithmetic = FLOAT32_ALLOWANCE * (abs(black_term) + abs(white_term) + abs(measured.astype(np.float64)))
        tolerance = storage_budget + arithmetic
        nearest = storage_budget * 0.5 + arithmetic
        at_limit = (abs(b) == FP16_LIMIT) | (abs(w) == FP16_LIMIT) | (abs(measured) == FP16_LIMIT)
        observed_support = np.any(measured != dest, axis=2)
        support = calibration_support[rows] | observed_support
        new_support += int(np.count_nonzero(observed_support & ~calibration_support[rows]))
        patterned_support += int(np.count_nonzero(support & fixed & np.any(dest != dest[..., :1], axis=-1)))
        alpha_differences += int(np.count_nonzero(fixed & (after[rows, ..., 3] != black[rows, ..., 3])))
        for kind, mask in (("fixedAlpha", fixed), ("otherAlpha", ~fixed)):
            all_pixels, affected_pixels = results[kind]
            all_pixels.add(mask, error, tolerance, nearest, at_limit)
            affected_pixels.add(mask & support, error, tolerance, nearest, at_limit)
    return {
        **{kind: {"allPixels": all_pixels.report(), "support": support.report()}
           for kind, (all_pixels, support) in results.items()},
        "matchingInputAlphaDifferentOutputAlphaPixels": alpha_differences,
        "observedSupportPixelsOutsideCalibration": new_support,
        "fixedAlphaSupportPixelsWithUnequalInputChannels": patterned_support,
    }


def check_controls(folder, original_before=None, original_after=None, coefficients=None):
    meta, shape, meta_digest = read_metadata(folder / "result.json")
    alpha, listed = meta["backgroundAlpha"], meta["controls"]
    nbytes = shape[0] * shape[1] * 8
    digests = {"result.json": meta_digest}

    def read(name, path=None):
        path = path if path is not None else folder / name
        with path.open("rb") as source:
            raw = source.read(nbytes + 1)
        if len(raw) != nbytes:
            raise ValueError(f"{path.name} has {len(raw)} bytes read, expected exactly {nbytes}.")
        image = np.frombuffer(raw, dtype="<f2").reshape(shape)
        if not np.isfinite(image).all():
            raise ValueError(f"{path.name} contains nonfinite RGBA.")
        digests[name] = sha256(raw).hexdigest()
        return image

    black = read("black.rgba16f")
    white = read("white.rgba16f")
    calibration_support = np.any((black[..., :3] != 0) | (white[..., :3] != 1), axis=2)
    alpha_differences = int(np.count_nonzero(black[..., 3] != white[..., 3]))
    plates = {}

    def measure(name, before, after=None):
        plates[name] = compare_plate(black, white, calibration_support, before,
                                     after if after is not None else read(name + ".rgba16f"), alpha)

    measure("gray", (0.5, 0.5, 0.5, alpha))
    pattern = read("pattern-before.rgba16f")
    if not np.any(pattern[..., :3] != pattern[..., :1]) or not np.any(pattern[..., :3] != pattern[0, 0, :3]):
        raise ValueError("RGB pattern must vary across pixels and color channels.")
    measure("pattern", pattern)
    del pattern
    if "green" in listed or (folder / "green.rgba16f").exists():
        measure("green", (0, 1, 0, alpha))
    required = tuple(plates)

    terrain_before = folder / "terrain-before.rgba16f"
    if "terrain" in listed or terrain_before.exists() or (folder / "terrain.rgba16f").exists():
        measure("terrain", read("terrain-before.rgba16f"))

    bundled_before = folder / "original-before.rgba16f"
    original_before = original_before or (bundled_before if bundled_before.exists() else None)
    original_status = "missing_before" if (folder / "original.rgba16f").exists() else "not_supplied"
    if original_before is not None:
        observed = read("original.rgba16f")
        if original_after is not None:
            captured = read("captured-original-after.rgba16f", original_after)
            if digests["captured-original-after.rgba16f"] != digests["original.rgba16f"]:
                raise ValueError("Bundle original differs from the supplied captured after image.")
            del captured
        measure("original", read("original-before.rgba16f", original_before), observed)
        original_status = "captured_after_matched" if original_after is not None else "before_supplied"
    elif original_after is not None:
        raise ValueError("Supply the corresponding captured before image with --original-after.")

    def alpha_compatible(plate):
        return plate["fixedAlpha"]["allPixels"]["pixels"] == shape[0] * shape[1] and (
            plate["matchingInputAlphaDifferentOutputAlphaPixels"] == 0)

    # Every observed region at the calibrated alpha is eligible for validation. Other-alpha
    # pixels remain in the report as a separate observation and do not qualify or veto a fit.
    if alpha_differences or not all(alpha_compatible(plates[name]) for name in required) or any(
            plate["matchingInputAlphaDifferentOutputAlphaPixels"] for plate in plates.values()):
        status = "incompatible_alpha_controls"
    elif any(plate["fixedAlpha"]["allPixels"]["rgbChannelOutliers"] for plate in plates.values()):
        status = "outside_rgb_tolerance"
    elif any(plate["fixedAlpha"]["allPixels"]["rgbChannelsAtFp16LimitInBlackWhiteOrObserved"]
             for plate in plates.values()):
        status = "inconclusive_fp16_limit"
    elif not plates["pattern"]["fixedAlphaSupportPixelsWithUnequalInputChannels"]:
        status = "inconclusive_pattern_support"
    else:
        status = "fixed_alpha_rgb_match"

    if coefficients is not None and status == "fixed_alpha_rgb_match":
        with coefficients.open("xb") as output:
            add = black[..., :3].astype(np.float64)
            np.savez_compressed(output, add=add, multiply=white[..., :3].astype(np.float64) - add,
                                destination_alpha=np.asarray(alpha))
    return {
        "schema": "draw-rgb-affine-check-v1",
        "status": status,
        "scope": "Per-channel linear RGB fit for one draw and the tested fixed destination alpha. "
                 "Output alpha is checked for consistency only. Other-alpha observations are separate. "
                 "Draw ownership, general background behavior and RGBA compositing are unverified.",
        "fit": {"formula": "out = M * dest + A", "M": "white - black", "A": "black", "destinationAlpha": alpha},
        "controlSequence": meta.get("sequence"),
        "crop": {key: meta[key] for key in ("x", "y", "width", "height", "targetWidth", "targetHeight")},
        "tolerance": {
            "absoluteLinearRgb": "|1-D|*step(B) + |D|*step(W) + step(Y) + arithmetic",
            "step": "Largest adjacent finite FP16 spacing. The budget allows one full code step per stored sample.",
            "arithmetic": "2*float32 machine epsilon*(abs((1-D)*B) + abs(D*W) + abs(Y))",
            "nearestRoundingBudget": "Half the FP16 storage terms, with the same arithmetic allowance.",
            "requiredOutliers": 0,
            "fp16Limit": "A stored sample at +/-65504 can conceal clipping and makes the fixed-alpha result inconclusive.",
        },
        "calibrationSupportPixels": int(np.count_nonzero(calibration_support)),
        "blackWhiteDifferentOutputAlphaPixels": alpha_differences,
        "supportDefinition": "Stored black or white differs from seeded RGB, or this plate changes RGB.",
        "originalEvidence": original_status,
        "requiredFixedAlphaControls": required,
        "plates": plates,
        "inputSha256": digests,
        "coefficientsFile": (str(coefficients) if coefficients is not None and status == "fixed_alpha_rgb_match" else None),
    }


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("controls", type=Path, help="Output of replay_draw_packet --rgb-controls")
    parser.add_argument("--original-before", type=Path, help="Captured RT0 before this same draw")
    parser.add_argument("--original-after", type=Path, help="Captured RT0 after, verified against original.rgba16f")
    parser.add_argument("--coefficients", type=Path, help="New NPZ for a successful fit, with linear RGB multiply and add arrays")
    args = parser.parse_args()
    try:
        report = check_controls(args.controls, args.original_before, args.original_after, args.coefficients)
    except (OSError, ValueError) as error:
        parser.exit(1, f"Cannot check RGB controls: {error}\n")
    print(json.dumps(report, indent=2, allow_nan=False))
    if report["status"] != "fixed_alpha_rgb_match":
        parser.exit(2)


if __name__ == "__main__":
    main()
