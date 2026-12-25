"""End-to-end check of real .fanref files after run_reference.py (0.8.0-dev, S4).

Uses the takes the hardware fixture recorded (never modifies them; works on
copies):

  gap     the budget take, whose references were dropped for most frames
          (reference_queue_limit): compare -> pack into .fanpack -> compare
          from the archive -> unpack. Every row keeps its recording index and
          Present; dropped frames stay "reference missing" with the recorder's
          reason; the results before and after packing are identical and the
          unpacked files are byte-identical.
  sampled the sampled ":ref-stage" take (references thinned in the middle
          of the take, stage windows on a coarser grid): compare -> pack
          (.fanop/.fanref/.fanstage) -> compare from the archive -> unpack;
          every row keeps its index and Present, every gap names its reason,
          the frames after each gap are compared again, results identical.
  export  the full reference take still exports (EXR) with the 0.7 exporter
          code, before and after packing.

    python -X utf8 check_reference_pipeline.py FIXTURE_OUTPUT_DIR WORK_DIR
"""
import hashlib
import json
from pathlib import Path
import shutil
import sys

HERE = Path(__file__).resolve().parent
sys.path.insert(0, str(HERE.parent.parent))
import compare_reference as cr  # noqa: E402
import export_fan_ae  # noqa: E402
import raw_pack  # noqa: E402


def check(ok, message):
    if not ok:
        raise RuntimeError(str(message))


def reference_takes(folder):
    takes = []
    for index in sorted(folder.glob("draws-*.json")):
        try:
            record = json.loads(index.read_bytes())
        except (ValueError, OSError):
            continue
        if record.get("referenceMode") == "selected_interval" and record.get("status") == "complete":
            takes.append((index, record))
    return takes


def copy_take(index, record, dest):
    dest.mkdir(parents=True)
    shutil.copyfile(index, dest / index.name)
    for row in record["frames"]:
        shutil.copyfile(index.parent / row["file"], dest / row["file"])
        for key in ("referenceFile", "stageFile"):
            if key in row:
                shutil.copyfile(index.parent / row[key], dest / row[key])
    return dest / index.name


def digests(folder):
    return {p.name: hashlib.sha256(p.read_bytes()).hexdigest() for p in folder.iterdir() if p.is_file()}


def stable(rows):
    return json.dumps([{k: v for k, v in r.items()} for r in rows], sort_keys=True, ensure_ascii=False)


def main(fixture, work):
    fixture, work = Path(fixture), Path(work)
    work.mkdir(parents=True, exist_ok=False)
    out = {}

    (budget_index, budget), = reference_takes(fixture / "budget")
    index = copy_take(budget_index, budget, work / "gap")
    files_before = digests(index.parent)
    summary, rows = cr.compare_sequence(cr.load_index(index))
    check([r["index"] for r in rows] == list(range(len(budget["frames"]))), "rows out of order")
    for row, frame in zip(rows, budget["frames"]):
        check(row["present"] == frame["present"], (row["index"], row["present"], frame["present"]))
        if frame["referenceStatus"] == "captured":
            check(row["status"] == "compared", row)
            check(row["references"]["interval"]["badPixels"] > 0, "the unselected spark was not found")
        else:
            check(row["status"] == "reference_missing" and row["reason"] == frame["referenceReason"], row)
    check(summary["referenceMissing"], "the budget take dropped no reference")
    packed = raw_pack.pack(index)
    check(not list(index.parent.glob("*.fanref")) and not list(index.parent.glob("*.fanop")), "originals left behind")
    summary2, rows2 = cr.compare_sequence(cr.load_index(index))
    check(stable(rows) == stable(rows2) and summary == summary2, "results differ after packing")
    raw_pack.unpack(index)
    check(digests(index.parent) == files_before, "unpacked files differ")
    cr.write_report(cr.load_index(index), summary, rows, work / "report-gap")
    out["gap"] = {"frames": len(rows), "compared": summary["compared"],
                  "referenceMissing": len(summary["referenceMissing"]),
                  "reasons": sorted({m["reason"] for m in summary["referenceMissing"]}),
                  "packedFiles": packed["frames"], "archiveBytes": packed["archiveBytes"]}

    sampled = [(i, r) for i, r in reference_takes(fixture / "sampling") if r.get("referenceSampling") == "head_then_doubling"]
    check(sampled, "no sampled take")
    index = copy_take(*sampled[0], work / "sampled")
    record = sampled[0][1]
    files_before = digests(index.parent)
    summary, rows = cr.compare_sequence(cr.load_index(index))
    gaps = 0
    for row, frame in zip(rows, record["frames"]):
        check(row["index"] == frame["index"] and row["present"] == frame["present"], (row["index"], row["present"]))
        if "referenceFile" in frame:
            check(row["status"] == "compared", row)
            check(("stage" in row["references"]) == ("stageFile" in frame), row)
        else:
            gaps += 1
            check(row["status"] == "reference_missing" and
                  row["absent"]["interval"]["label"] in ("主动抽样跳过", "预算不足"), row)
    later = [r for r in rows if r["index"] > summary["unobserved"][0]] if summary["unobserved"] else []
    check(any(r["status"] == "compared" for r in later), "nothing compared after the first gap")
    raw_pack.pack(index)
    check(not list(index.parent.glob("*.fanstage")), "stage files left behind after packing")
    summary2, rows2 = cr.compare_sequence(cr.load_index(index))
    check(stable(rows) == stable(rows2) and summary == summary2, "results differ after packing (sampled)")
    raw_pack.unpack(index)
    check(digests(index.parent) == files_before, "unpacked files differ (sampled)")
    out["sampled"] = {"frames": len(rows), "compared": summary["compared"], "gaps": gaps,
                      "absent": {k: {label: len(v) for label, v in by.items()}
                                 for k, by in summary["absentByReference"].items()}}

    # One reference deliberately removed in the middle of a fully captured take.
    takes = reference_takes(fixture / "session")
    full = next((i, r) for i, r in takes if all(f["referenceStatus"] == "captured" for f in r["frames"]))
    index = copy_take(*full, work / "hole")
    record = json.loads(index.read_bytes())
    hole = len(record["frames"]) // 2
    row = record["frames"][hole]
    (index.parent / row.pop("referenceFile")).unlink()
    for key in ("referenceBytes", "referenceTiles", "referenceNonFinite"):
        row.pop(key)
    row.update(referenceStatus="skipped", referenceReason="test_removed_reference")
    index.write_text(json.dumps(record), encoding="utf-8")
    raw_pack.pack(index)
    summary, rows = cr.compare_sequence(cr.load_index(index))
    expected = [{"index": hole, "present": row["present"], "reason": "test_removed_reference"}]
    check(summary["referenceMissing"] == expected, summary["referenceMissing"])
    for r, frame in zip(rows, record["frames"]):
        check(r["index"] == frame["index"] and r["present"] == frame["present"], (r["index"], r["present"]))
        if r["index"] != hole:
            check(r["status"] == "compared", r)
    after_hole = [r for r in rows if r["index"] > hole]
    check(after_hole and all(r["status"] == "compared" for r in after_hole), "frames after the hole were not compared")
    out["hole"] = {"frames": len(rows), "removed": hole, "comparedAfterHole": len(after_hole),
                   "presentAfterHole": after_hole[0]["present"]}

    index = copy_take(*full, work / "export")
    export_fan_ae.export_paced(index, work / "export-raw", formats=["exr"])
    raw_pack.pack(index)
    export_fan_ae.export_paced(index, work / "export-packed", formats=["exr"])
    a = {p.relative_to(work / "export-raw").as_posix(): hashlib.sha256(p.read_bytes()).hexdigest()
         for p in (work / "export-raw").rglob("*.exr")}
    b = {p.relative_to(work / "export-packed").as_posix(): hashlib.sha256(p.read_bytes()).hexdigest()
         for p in (work / "export-packed").rglob("*.exr")}
    check(a and a == b, "EXR layers differ between the unpacked and packed exports")
    out["export"] = {"exrFiles": len(a), "identicalAfterPacking": True}
    (work / "results.json").write_text(json.dumps(out, ensure_ascii=False, indent=1) + "\n", encoding="utf-8")
    print(json.dumps(out, ensure_ascii=False, indent=1))


if __name__ == "__main__":
    main(*sys.argv[1:3])
