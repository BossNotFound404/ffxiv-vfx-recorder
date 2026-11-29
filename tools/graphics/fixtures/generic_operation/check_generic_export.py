"""Export a generic fixture recording to EXR and verify the EXR composite on the held-out ground.

0.6: the same native recording is exported three times -- 0.5.2-compatible
(float32, full frame), 0.6 default (half, cropped) and 0.6 default again after
the raw frames were folded into the lossless archive -- and all three are
compared against the held-out ground and against each other.
"""
import json, sys, time
from pathlib import Path
import numpy as np
import OpenEXR
sys.path.insert(0, str(Path(sys.argv[1]) / "tools" / "graphics"))
import pack_fan_operations as P
import raw_pack

session = Path(sys.argv[2]); out = Path(sys.argv[3])
index = next(p for p in session.glob("draws-*-shot-*.json")
             if json.loads(p.read_bytes()).get("schema") == P.GENERIC_SCHEMA and json.loads(p.read_bytes()).get("status") == "complete")


def plane(name):
    return np.frombuffer((session / name).read_bytes(), "<f2").reshape(180, 320, 4)[..., :3].astype(np.float64)


def exr(path, identity):
    with OpenEXR.File(str(path)) as f:
        (x0, y0), (x1, y1) = [tuple(map(int, v)) for v in f.header()["dataWindow"]]
        (_, _), (w1, h1) = [tuple(map(int, v)) for v in f.header()["displayWindow"]]
        ch = f.channels()
        data = np.stack([ch[c].pixels for c in "RGB"], -1) if "R" in ch else ch["RGB"].pixels.copy()
    full = np.full((h1 + 1, w1 + 1, 3), identity, np.float64)
    full[y0:y1 + 1, x0:x1 + 1] = data
    return full


def folder_bytes(path):
    return sum(p.stat().st_size for p in Path(path).rglob("*") if p.is_file())


ground = plane("holdout-ground.rgba16f"); refs = {n: plane(f"holdout-{n}.rgba16f") for n in (3, 6)}
raw_bytes = sum((index.parent / f["file"]).stat().st_size for f in json.loads(index.read_bytes())["frames"])
runs = {}
for name, options, pack_first in (("legacy052", dict(precision="full", crop=False, coverage=True), False),
                                  ("default06", {}, False), ("fromArchive06", {}, True)):
    if pack_first:
        packed = raw_pack.pack(index)
    started = time.perf_counter()
    report = P.export(index, out / name, 60, **options)
    worst = 0.0
    for i in range(len(report["sourceFrames"])):
        tag = f"{i+1:06}"
        comp = ground * exr(out / name / "01-multiply" / f"multiply_{tag}.exr", 1.0) + \
            exr(out / name / "02-add" / f"add_{tag}.exr", 0.0)
        worst = max(worst, min(np.abs(comp - r).max() for r in refs.values()))
    runs[name] = {"exrCompositeMaxAbsError": worst, "seconds": round(time.perf_counter() - started, 3),
                  "outputBytes": folder_bytes(out / name), "peakMemoryBytes": report["performance"]["peakMemoryBytes"],
                  "sourceFrames": report["sourceFrames"]}

# Same raw recording, three exports: frames must be the same source bytes.
assert runs["legacy052"]["sourceFrames"] == runs["default06"]["sourceFrames"] == runs["fromArchive06"]["sourceFrames"]
layer_diff = 0.0
for i in range(len(runs["legacy052"]["sourceFrames"])):
    tag = f"{i+1:06}"
    for folder, prefix, identity in (("01-multiply", "multiply", 1.0), ("02-add", "add", 0.0)):
        a = exr(out / "legacy052" / folder / f"{prefix}_{tag}.exr", identity)
        b = exr(out / "default06" / folder / f"{prefix}_{tag}.exr", identity)
        c = exr(out / "fromArchive06" / folder / f"{prefix}_{tag}.exr", identity)
        assert np.array_equal(b, c), "export from the archive differs"
        layer_diff = max(layer_diff, float(np.abs(a - b).max()))
for run in runs.values():
    run.pop("sourceFrames")
raw_pack.unpack(index)
print(json.dumps({"index": index.name, "format": report["format"], "frames": len(report["sourceFrames"]),
                  "importer": sorted(p.name for p in (out / "default06").glob("*.jsx")),
                  "affineMismatch": report["affineMismatchSourceFrames"],
                  "rawBytes": raw_bytes, "archiveBytes": packed["archiveBytes"], "packSeconds": packed["seconds"],
                  "maxLayerDifferenceLegacyVsDefault": layer_diff, "runs": runs}, ensure_ascii=False))
assert max(r["exrCompositeMaxAbsError"] for r in runs.values()) < 0.002
assert layer_diff <= 2.0 ** -11 * 4
