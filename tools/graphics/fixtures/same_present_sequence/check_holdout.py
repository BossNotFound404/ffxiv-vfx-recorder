"""Check every exported RGB state against that phase's actual alternate D3D11 render."""
import argparse
from hashlib import sha256
import json
from pathlib import Path
import sys

import numpy as np
import OpenEXR

sys.path.insert(0, str(Path(__file__).resolve().parents[2]))
from pack_group_sequence import load_clip, read, require


def verify(path, package, phase_map=None):
    cfg=json.loads((package/"sequence.json").read_bytes())
    clip,frames,anchor,_=load_clip(path.resolve())
    require(clip["clipId"]==cfg["clipId"] and anchor==cfg["sourceClipSha256"] and len(frames)==cfg["count"],
            "Export does not match actual native clip")
    phases=list(range(len(frames)))
    if phase_map is not None:
        proof=json.loads(phase_map.read_bytes())
        require(proof["schema"]=="independent-animation-phase-map-v1" and proof["clipSha256"]==anchor
                and proof["referenceAllFourStagesByteExact"] is True and sorted(proof["phases"])==phases,
                "Unexpected fixture phase mapping")
        phases=proof["phases"]
    width,height=cfg["crop"]["width"],cfg["crop"]["height"]
    measurements=[]
    grounds=set()
    limit=2*np.finfo(np.float16).eps
    for i,frame in enumerate(frames):
        ref=json.loads(frame["path"].read_bytes())
        first=ref["events"][ref["drawMulti"]["selectedOrdinals"][0]-1]["pixelCapture"]
        def plane(filename):
            blob=read(path.parent/filename,width*height*8)
            array=np.frombuffer(blob,"<f2").reshape(height,width,4).astype("f4")
            require(np.isfinite(array).all(),"Non-finite GPU readback")
            return array[:,:,:3],sha256(blob).hexdigest()
        a,_=plane(first["beforeFile"])
        b,ground_digest=plane(f"holdout-{phases[i]}.before.rgba16f")
        c,end_digest=plane(f"holdout-{phases[i]}.after.rgba16f")
        require(ground_digest not in grounds and np.all(np.any(a!=b,axis=2)), "Alternate GPU ground is not distinct everywhere")
        grounds.add(ground_digest)
        values=[]
        for name in ("multiply","add"):
            layer=package/name/f"{i+1:06}.exr"
            require(sha256(layer.read_bytes()).hexdigest()==cfg["frames"][i]["layers"][name],"Exported layer bytes changed")
            with OpenEXR.File(str(layer)) as img:
                values.append(img.channels()["RGB"].pixels.copy())
        delta=np.max(np.abs(b*values[0]+values[1]-c),axis=2)
        require(np.isfinite(delta).all() and np.max(delta)<=limit,"Animated state failed its alternate whole-render test")
        wrong=[]
        for name in ("multiply","add"):
            slot=(i+1)%len(frames)+1
            with OpenEXR.File(str(package/name/f"{slot:06}.exr")) as img:
                wrong.append(img.channels()["RGB"].pixels.copy())
        wrong_error=np.max(np.abs(b*wrong[0]+wrong[1]-c),axis=2)
        wrong_count=int((wrong_error>limit).sum())
        require(wrong_count>0,"This fixture does not distinguish adjacent foreground states")
        measurements.append(dict(index=i,present=frame["present"],groundSha256=ground_digest,actualEndSha256=end_digest,
                                 changedGroundPixels=int(np.any(b!=a,axis=2).sum()),outlierPixels=int((delta>limit).sum()),
                                 wrongPhaseOutlierPixels=wrong_count,
                                 mean=float(delta.mean()),p95=float(np.quantile(delta,.95)),maximum=float(delta.max())))
    return dict(schema="animated-fixture-ground-test-v1",sourceClipSha256=anchor,sequenceContentSha256=cfg["contentSha256"],
                measured="independent_complete_fixture_rgb",source="local D3D11 test renderer",frames=measurements,
                rgbErrorLimit=float(limit),totalChangedGroundPixels=sum(r["changedGroundPixels"] for r in measurements))


if __name__=="__main__":
    p=argparse.ArgumentParser(description=__doc__); p.add_argument("clip",type=Path); p.add_argument("sequence",type=Path)
    p.add_argument("-o",type=Path,required=True);p.add_argument("--phase-map",type=Path); args=p.parse_args()
    record=verify(args.clip,args.sequence,args.phase_map)
    with args.o.open("x",encoding="utf-8") as f:
        f.write(json.dumps(record,indent=2)+"\n")
