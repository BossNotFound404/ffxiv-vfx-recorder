"""Exercise negative cases against a real captured clip, including rehashed contradictory frames."""
import argparse
import copy
from hashlib import sha256
import json
from pathlib import Path
import shutil
from tempfile import TemporaryDirectory
import sys

sys.path.insert(0, str(Path(__file__).resolve().parents[2]))

from pack_group_sequence import export, load_clip, timeline


def negative_cases(clip):
    base=clip.resolve().parent
    manifest=json.loads(clip.read_bytes()); successes=[]
    def rejected(name,fn):
        try: fn()
        except (ValueError,TypeError,KeyError,IndexError,OSError):
            successes.append(name)
        else: raise AssertionError("Unexpectedly accepted "+name)

    def run(name, edit):
        with TemporaryDirectory() as temp:
            local=Path(temp); m=copy.deepcopy(manifest)
            for row in m["frames"]:
                shutil.copyfile(base/row["report"],local/row["report"])
                for f in base.glob(row["report"]+".draw-*.packet"): shutil.copyfile(f,local/f.name)
            edit(local,m)
            dst=local/clip.name; dst.write_text(json.dumps(m))
            closing=json.loads((clip.parent/(clip.name+".closed")).read_bytes())
            closing["indexSha256"]=sha256(dst.read_bytes()).hexdigest()
            (local/(clip.name+".closed")).write_text(json.dumps(closing))
            rejected(name,lambda: load_clip(dst))

    def change_doc(index,mutate):
        def edit(folder,m):
            row=m["frames"][index]; path=folder/row["report"]
            doc=json.loads(path.read_bytes()); mutate(doc)
            raw=json.dumps(doc).encode(); path.write_bytes(raw); row["sha256"]=sha256(raw).hexdigest()
        return edit

    run("missing middle frame",lambda d,m:m["frames"].pop(1))
    run("duplicate present",lambda d,m:m["frames"][1].update(present=m["frames"][0]["present"]))
    run("reversed QPC",lambda d,m:m["frames"][1].update(qpc=m["frames"][0]["qpc"]-1))
    run("unmeasured tail",lambda d,m:m.pop("endQpc"))
    run("reported as fixed-rate",lambda d,m:m.update(sourceFps=60))
    run("unsealed partial clip",lambda d,m:m.update(status="partial"))
    run("counter frequency changed",change_doc(2,lambda x:x["sequenceTiming"].update(qpcFrequency=1)))
    run("inactive frame",change_doc(1,lambda x:x["sequenceTiming"].update(active=False)))
    run("unknown frame state",change_doc(1,lambda x:x.pop("sequenceTiming")))
    run("different group order",change_doc(1,lambda x:x["drawMulti"]["selectedOrdinals"].reverse()))
    run("session replaced",change_doc(1,lambda x:x.update(drawIdentitySession="0"*32)))
    run("different direct geometry",change_doc(1,lambda x:x["events"][1].update(elementCount=6)))
    run("changed target view",change_doc(1,lambda x:x["events"][1]["pixelCapture"].update(targetViewId=99999)))
    run("sampled draw inactive",change_doc(1,lambda x:x["events"][1]["pixelCapture"].update(rgbByteChangedPixels=0)))
    run("tampered report",lambda d,m:(d/m["frames"][1]["report"]).write_bytes(b"{}"))
    run("missing packet",lambda d,m:next(d.glob(m["frames"][1]["report"]+".draw-*.packet")).unlink())
    run("moved filename",lambda d,m:m["frames"][1].update(report="../capture.json"))
    run("last sample not covered",lambda d,m:m.update(endQpc=m["frames"][-1]["qpc"]))
    run("changed end tick despite valid later time",lambda d,m:m.update(endQpc=m["endQpc"]+100))
    rejected("display grid drops a captured state",lambda:timeline([10,11],18,10000))
    rejected("falsely labeled FPS",lambda:timeline([0,500],1000,1000,30))
    return successes


if __name__=="__main__":
    p=argparse.ArgumentParser(description=__doc__);p.add_argument("clip",type=Path);p.add_argument("-o",type=Path,required=True)
    p.add_argument("--static",type=Path);p.add_argument("--draw-review-folder",type=Path)
    a=p.parse_args(); good=negative_cases(a.clip)
    report={"rejected":good}
    if a.static:
        if not a.draw_review_folder:p.error("--static requires --draw-review-folder")
        with TemporaryDirectory() as d:
            dst=Path(d)/"static-export"
            try: export(a.static,dst,a.draw_review_folder)
            except ValueError as error:
                if str(error)!="所有采样状态的图层像素相同，无法证明动画。" or dst.exists(): raise
                good.append("real GPU static-only sequence")
                report["staticRefusal"]={"sourceClipSha256":sha256(a.static.read_bytes()).hexdigest(),
                                         "reason":str(error),"outputCreated":False}
            else:raise AssertionError("Static fixture was published")
    report["count"]=len(good)
    with a.o.open("x",encoding="utf-8") as f: json.dump(report,f,indent=2,ensure_ascii=False)
    print("Rejected",len(good),"invalid clips")
