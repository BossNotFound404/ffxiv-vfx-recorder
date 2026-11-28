"""Export a generic fixture recording to EXR and verify the EXR composite on the held-out ground."""
import json, sys, struct
from pathlib import Path
import numpy as np
import OpenEXR
sys.path.insert(0, str(Path(sys.argv[1]) / "tools" / "graphics"))
import pack_fan_operations as P

session = Path(sys.argv[2]); out = Path(sys.argv[3])
index = next(p for p in session.glob("draws-*-shot-*.json")
             if json.loads(p.read_bytes()).get("schema") == P.GENERIC_SCHEMA and json.loads(p.read_bytes()).get("status") == "complete")
report = P.export(index, out, 60)
def plane(name):
    return np.frombuffer((session / name).read_bytes(), "<f2").reshape(180, 320, 4)[..., :3].astype(np.float64)
def exr(path):
    with OpenEXR.File(str(path)) as f:
        ch = f.channels()
        return np.stack([ch[c].pixels.astype(np.float64) for c in "RGB"], -1) if "R" in ch else ch["RGB"].pixels.astype(np.float64)
ground = plane("holdout-ground.rgba16f"); refs = {n: plane(f"holdout-{n}.rgba16f") for n in (3, 6)}
worst = 0.0
for i in range(len(report["sourceFrames"])):
    tag = f"{i+1:06}"
    comp = ground * exr(out / "01-multiply" / f"multiply_{tag}.exr") + exr(out / "02-add" / f"add_{tag}.exr")
    worst = max(worst, min(np.abs(comp - r).max() for r in refs.values()))
print(json.dumps({"index": index.name, "format": report["format"], "frames": len(report["sourceFrames"]),
                  "importer": sorted(p.name for p in out.glob("*.jsx")), "affineMismatch": report["affineMismatchSourceFrames"],
                  "exrCompositeMaxAbsError": worst}, ensure_ascii=False))
assert worst < 0.002
