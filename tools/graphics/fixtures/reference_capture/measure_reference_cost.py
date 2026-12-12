"""What the same-frame reference costs at 2560x1440 (0.8.0-dev, S5).

Builds the reference fixture at 8x scale (2560x1440, the shapes scaled with
it, so the effect covers a large part of the screen), then records the same
generic take in three configurations, in turn: main only, ":ref" (selected
interval) and ":ref-stage" (interval + experimental rule C stage window),
and compares, per take:
missed 60 Hz slots, the longest gap between captured samples, the game's
Present rate, skipped references and why, the reference queue peak and the
bytes written. A second session sets ReferenceDiskReserveGiB so that every
reference write fails the disk reserve: all references (both windows) must
yield, every main frame must still be written.

    python -X utf8 measure_reference_cost.py OUTPUT --reshade dxgi.dll --addon X.addon64 [--frames 240 --rounds 2]
"""
import argparse
import json
from pathlib import Path
import shutil
import statistics
import subprocess
import time

import run_reference as rr

HERE = Path(__file__).resolve().parent


def timeline(frames, freq, key, name):
    """Where on the take's time axis a window was observed (ms from the first main sample)."""
    t0 = frames[0]["qpc"]
    ms = lambda f: round((f["qpc"] - t0) * 1000 / freq, 1)
    seen = [f for f in frames if key in f]
    if not seen:
        return {name + "Observed": 0, name + "LongestUnobservedMs": ms(frames[-1])}
    edges = [ms(frames[0])] + [ms(f) for f in seen] + [ms(frames[-1])]
    # Unobserved span: between consecutive observations, plus the opening before
    # the first and the end after the last observation (the take stops at its last sample).
    spans = [b - a for a, b in zip(edges, edges[1:])]
    return {name + "Observed": len(seen),
            name + "First": {"index": seen[0]["index"], "ms": ms(seen[0])},
            name + "Last": {"index": seen[-1]["index"], "ms": ms(seen[-1])},
            name + "LastToEndMs": round(ms(frames[-1]) - ms(seen[-1]), 1),
            name + "LongestUnobservedMs": round(max(spans), 1),
            name + "ObservedInThirds": [sum(1 for f in seen if k * len(frames) // 3 <= f["index"] < (k + 1) * len(frames) // 3)
                                        for k in range(3)]}


def take_stats(folder, index, seconds):
    frames = index["frames"]
    freq = index["qpcFrequency"]
    gaps = [(b["qpc"] - a["qpc"]) * 1000 / freq for a, b in zip(frames, frames[1:])]
    presents = [p["qpc"] for p in index.get("observedPresents", [])]
    present_gaps = [(b - a) * 1000 / freq for a, b in zip(presents, presents[1:])]
    main_bytes = sum((folder / f["file"]).stat().st_size for f in frames)
    ref_bytes = sum((folder / f["referenceFile"]).stat().st_size for f in frames if "referenceFile" in f)
    stage_bytes = sum((folder / f["stageFile"]).stat().st_size for f in frames if "stageFile" in f)
    out = {"status": index["status"], "frames": len(frames), "recordSeconds": round(seconds, 2),
           "missedSlots": index["sampleGrid"]["missedSlots"],
           "maxSampleGapMs": round(max(gaps), 2), "medianSampleGapMs": round(statistics.median(gaps), 2),
           "sampleRateHz": round(1000 / statistics.median(gaps), 1),
           # Missed main slots by time: where on the take the 60 Hz grid was not met.
           "lateSamplesInThirds": [sum(1 for k, g in enumerate(gaps) if g > 25 and j * len(gaps) // 3 <= k < (j + 1) * len(gaps) // 3)
                                   for j in range(3)],
           "lateSamplesLastSecond": sum(1 for g in gaps[-60:] if g > 25),
           "presentRateHz": round(1000 / statistics.median(present_gaps), 1) if present_gaps else None,
           "maxPresentGapMs": round(max(present_gaps), 2) if present_gaps else None,
           "mainBytes": main_bytes, "referenceBytes": ref_bytes, "stageBytes": stage_bytes,
           "spill": index.get("writerMode"), "spillReason": index.get("spillReason")}
    if "referenceMode" in index:
        reasons = {}
        for f in frames:
            if f["referenceStatus"] != "captured":
                key = f"{f['referenceStatus']}:{f['referenceReason']}"
                reasons[key] = reasons.get(key, 0) + 1
        out.update(referenceCounts=index["referenceCounts"], referenceNotCaptured=reasons,
                   referencePeakQueueBytes=index["referencePeakQueueBytes"],
                   referenceTilesMedian=statistics.median(f.get("referenceTiles", 0) for f in frames if "referenceFile" in f)
                   if any("referenceFile" in f for f in frames) else 0)
    if "referenceMode" in index:
        out.update(timeline(frames, freq, "referenceFile", "interval"))
        out.update(referenceSampling=index.get("referenceSampling"),
                   referenceFinalStride=index.get("referenceFinalStride"),
                   referenceThinned=index.get("referenceThinned"))
    if "stageMode" in index:
        out.update(timeline(frames, freq, "stageFile", "stage"))
        out.update(stageFinalStride=index.get("stageFinalStride"), stagePeakQueueBytes=index.get("stagePeakQueueBytes"),
                   samePresentPairs=sum("referenceFile" in f and "stageFile" in f for f in frames))
    if "stageMode" in index:
        reasons = {}
        for f in frames:
            if f["stageStatus"] != "captured":
                key = f"{f['stageStatus']}:{f['stageReason']}"
                reasons[key] = reasons.get(key, 0) + 1
        captured = [f for f in frames if "stageFile" in f]
        out.update(stageCounts=index["stageCounts"], stageNotCaptured=reasons,
                   stageFirstMissing=next((f["index"] for f in frames if f["stageStatus"] != "captured"), None),
                   stageTilesMedian=statistics.median(f["stageTiles"] for f in captured) if captured else 0)
    return out


CONFIGS = (("main", ""), ("interval", ":ref"), ("both", ":ref-stage"))


def record(session, keys, frames, suffix):
    started = time.monotonic()
    path, index, _ = session.request(0, f":generic-manual60:{frames}:{keys}" + suffix, seconds=180)
    stats = take_stats(session.folder, index, time.monotonic() - started)
    # Several GiB per take at this size: keep the index, drop the payloads.
    for f in index["frames"]:
        for key in ("file", "referenceFile", "stageFile"):
            if key in f:
                (session.folder / f[key]).unlink(missing_ok=True)
    return stats


def main():
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("output", type=Path)
    parser.add_argument("--reshade", required=True, type=Path)
    parser.add_argument("--addon", required=True, type=Path)
    parser.add_argument("--frames", type=int, default=240)
    parser.add_argument("--rounds", type=int, default=2)
    args = parser.parse_args()
    compiler = shutil.which("cl.exe")
    rr.check(compiler is not None, "Run from an x64 Native Tools Command Prompt")
    output = args.output.resolve()
    output.mkdir(parents=True, exist_ok=False)
    build = output / "build"
    build.mkdir()
    exe = build / "fixture.exe"
    subprocess.run([compiler, "/nologo", "/std:c++17", "/EHsc", "/O2", "/W4", "/utf-8", "/DFIXTURE_SCALE=8",
                    str(HERE / "fixture.cpp"), "/link", "d3d11.lib", "dxgi.lib", "user32.lib", "d3dcompiler.lib",
                    "/out:" + str(exe)], cwd=build, check=True, stdout=subprocess.DEVNULL)
    results = {"schema": "reference-cost-v2", "target": [2560, 1440], "frames": args.frames,
               "freeDiskBytesBefore": shutil.disk_usage(output).free, "takes": []}
    with rr.launch(output / "session", exe, args.reshade, args.addon) as session:
        crack, smoke = rr.identity_keys(session)
        keys = f"{crack},{smoke}"
        for round_ in range(args.rounds):
            for name, suffix in CONFIGS:
                stats = record(session, keys, args.frames, suffix)
                stats.update(round=round_ + 1, config=name)
                results["takes"].append(stats)
                print(json.dumps(stats, ensure_ascii=False))
    with rr.launch(output / "disk", exe, args.reshade, args.addon, "ReferenceDiskReserveGiB=1000000\n") as session:
        crack, smoke = rr.identity_keys(session)
        path, index, _ = session.request(0, f":generic-manual60:{args.frames}:{crack},{smoke}:ref-stage", seconds=180)
        frames = index["frames"]
        rr.check(index["status"] == "complete" and len(frames) == args.frames, index["status"])
        rr.check(all((session.folder / f["file"]).is_file() for f in frames), "a main frame is missing")
        reasons = sorted({(f["referenceStatus"], f["referenceReason"]) for f in frames})
        rr.check(not any("referenceFile" in f or "stageFile" in f for f in frames),
                 "a reference was written past the disk reserve")
        # The main material must still be readable after both windows yielded.
        import pack_fan_operations
        for f in (frames[0], frames[len(frames) // 2], frames[-1]):
            emission, gain, _, _ = pack_fan_operations.decode_frame(session.folder / f["file"], f,
                                                                    index["fullTargetWidth"], index["fullTargetHeight"])
            rr.check(gain.shape[:2] == (index["fullTargetHeight"], index["fullTargetWidth"]), "a main frame is unreadable")
        stage = sorted({(f["stageStatus"], f["stageReason"]) for f in frames})
        results["diskYield"] = {"frames": len(frames), "status": index["status"], "referenceOutcomes": reasons,
                                "stageOutcomes": stage, "mainFramesDecoded": 3}
    (output / "results.json").write_text(json.dumps(results, ensure_ascii=False, indent=1) + "\n", encoding="utf-8")
    print(json.dumps(results, ensure_ascii=False, indent=1))


if __name__ == "__main__":
    main()
