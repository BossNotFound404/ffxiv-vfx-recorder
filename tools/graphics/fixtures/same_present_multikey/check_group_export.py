"""Run the packaged group reviewer, re-audit its receipt, and measure its EXRs on the independent GPU ground."""
import argparse
import hashlib
import json
from pathlib import Path
import subprocess

import numpy as np
import OpenEXR


def require(condition, problem):
    if not condition:
        raise ValueError(str(problem))


def sha(path):
    return hashlib.sha256(path.read_bytes()).hexdigest()


def select(index, root, mode):
    records = [r for r in index["checks"] if r.get("mode") == mode and r["session"] == "packet-enabled"
               and r["status"] == "contiguous_evidence"]
    require(len(records) == 1, "Expected one positive hardware fixture report for this ground")
    name = records[0]["report"]
    require(Path(name).name == name, "Invalid report filename")
    path = root/"packet-enabled"/name
    frame = json.loads(path.read_bytes())
    group = frame["drawMulti"]
    require(frame["pixelCaptureMode"] == "draw_multi_key_rt0" and group["selectedOrdinals"] == [2, 3, 4]
            and group["packetRequested"] is (mode == 16) and group["status"] == "contiguous_evidence"
            and group["transferVerified"] is False, "Wrong captured draw sequence")
    return path, frame


def invoke(tool, report, *arguments):
    complete = subprocess.run([str(tool), "group-review", str(report), *map(str, arguments)],
                              capture_output=True, encoding="utf-8", errors="replace", timeout=120)
    require(complete.returncode == 0, complete.stderr or complete.stdout or f"Reviewer exited with {complete.returncode}")
    return json.loads(complete.stdout)


def read_rgb(path, shape):
    with OpenEXR.File(str(path)) as image:
        pixels = image.channels()["RGB"].pixels
        require(pixels.shape == shape and pixels.dtype == np.float32 and np.isfinite(pixels).all(),
                "Invalid RGB EXR plane")
        return pixels.astype(np.float64)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("results", type=Path, help="results.json written by run_fixture.py")
    parser.add_argument("output", type=Path, help="new result directory")
    parser.add_argument("--review", required=True, type=Path, help="VfxDrawReview.exe with group-review support")
    parser.add_argument("--replay", required=True, type=Path, help="the replay_draw_packet.exe used by run_fixture.py")
    args = parser.parse_args()
    source = args.results.resolve(strict=True)
    output = args.output.resolve()
    tool, replay = args.review.resolve(strict=True), args.replay.resolve(strict=True)
    index = json.loads(source.read_bytes())
    require(index["schema"] == "same-present-multikey-hardware-fixture-v1" and
            index["heldOut"]["allThreePrivateRendersByteExact"] is True, "A passing native fixture is required")
    replay_digest = sha(replay)
    require(replay_digest == index["replaySha256"], "Replay program differs from the preceding hardware test")
    reference, frame = select(index, source.parent, 16)
    alternate, other = select(index, source.parent, 17)
    require(frame["drawIdentitySession"] == other["drawIdentitySession"] and
            all(frame["events"][n]["identity"] == other["events"][n]["identity"] for n in (1, 2, 3)),
            "Independent GPU draw identities differ")

    output.mkdir(parents=True, exist_ok=False)
    layers = output/"group-review"
    summary = invoke(tool, reference, "-o", layers, "--replay", replay, "--trusted-replay-sha256", replay_digest)
    receipt_file = layers/"review.json"
    receipt_sha = summary["reviewSha256"]
    require(summary["status"] == "group_layers" and summary["sourceSha256"] == sha(reference)
            and receipt_sha == sha(receipt_file), "Review summary and retained receipt differ")
    require(invoke(tool, reference, "--audit", layers, "--receipt-sha256", receipt_sha) == summary,
            "Independent receipt re-audit failed")
    receipt = json.loads(receipt_file.read_bytes())
    require(receipt["schema"] == "same-present-group-review-v1" and receipt["status"] == "group_layers"
            and receipt["sourceSha256"] == sha(reference) and receipt["ordinals"] == [2, 3, 4]
            and receipt["original"]["status"] == "exact_sequential_rgba16f" and receipt["original"]["outlierPixels"] == 0
            and receipt["perDrawControls"]["status"] == "verified_tested_draws" and receipt["perDrawControls"]["verifiedCount"] == 3
            and receipt["wholeGroupHeldOut"]["status"] == "not_measured", "Unexpected claim or control count")

    shape = (180, 320, 3)
    def ground(report, native, mode, side):
        marker = "before" if side == "before" else "after"
        cap = native["events"][1 if side == "before" else 3]["pixelCapture"]
        direct = report.parent/f"direct-{mode}.{marker}.rgba16f"
        require(sha(direct) == cap[side+"Sha256"], "Direct GPU plane differs from captured plane")
        pixel = np.fromfile(direct, "<f2").reshape(180, 320, 4)[..., :3].astype(np.float64)
        require(np.isfinite(pixel).all(), "Non-finite GPU input")
        return pixel

    first_background = ground(reference, frame, 16, "before")
    second_background = ground(alternate, other, 17, "before")
    expected = ground(alternate, other, 17, "after")
    changed = int(np.any(first_background != second_background, axis=2).sum())
    require(changed == shape[0]*shape[1], "Independent textured ground did not cover every pixel")
    names = ["01-multiply.exr", "02-add.exr"]
    require(set(receipt["outputSha256"]) == set(names) and
            all(sha(layers/name) == receipt["outputSha256"][name] for name in names), "Exported EXR digest mismatch")
    gain, emission = (read_rgb(layers/name, shape) for name in names)
    error = np.abs(second_background*gain + emission - expected).max(axis=2)
    tolerance = 2/1024
    require(float(error.max()) < tolerance, "Exported EXRs failed on the independent whole-group background")
    measurement = {"schema": "same-present-group-export-fixture-v1", "sourceSha256": sha(reference),
                   "independentReportSha256": sha(alternate), "groupReviewExeSha256": sha(tool),
                   "receiptSha256": receipt_sha, "auditPassed": True, "outputSha256": receipt["outputSha256"],
                   "changedGroundPixels": changed, "maxAbsoluteLinearRgbError": float(error.max()),
                   "p95AbsoluteLinearRgbError": float(np.quantile(error, .95)),
                   "pixelsAtOrAboveTolerance": int((error >= tolerance).sum()), "tolerance": tolerance}
    (output/"checked-group-export.json").write_text(json.dumps(measurement, indent=2)+"\n", encoding="utf-8")
    print(json.dumps(measurement))


if __name__ == "__main__":
    main()
