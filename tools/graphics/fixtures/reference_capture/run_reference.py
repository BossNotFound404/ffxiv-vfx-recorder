"""Hardware fixture for the 0.8.0-dev same-frame reference (stage 2, S3).

Builds fixture.exe, runs it under ReShade with the draw probe add-on and
records generic takes of the crack + smoke draws (the spark in between is not
selected). Checks, against truth planes the fixture rendered itself:

  ref       every frame has a captured reference; `before` equals the target
            after ground A, `after` equals the full pass, bit for bit; tiles
            left out never change; before * Multiply + Add matches `after`
            except where the unselected spark drew (found, cause undetermined)
  switch    selected draw -> other render target -> late overwrite of the
            target: `after` still holds the state right after the smoke
  clear     selected draw -> clear the target: `after` is not the clear color
  present   selected draw -> Present directly
  abba      A -> B -> A: the take stops with operation_multiple_render_targets
  stage     ":ref-stage" (experimental rule C window, diagnostic): on the
            standard pass the window is ground A -> full pass, bit for bit;
            stage-abba (mode 6) an extra blended draw into a same-size,
            same-format target B and back into A: the stage window is
            incomparable (stage_multiple_targets), the interval stays captured;
            stage-glow (mode 7) frames with only the unselected spark: no
            interval reference, but a stage window holding ground -> spark;
            empty (mode 8) an operator-designated empty sample: the spark
            difference of the standard pass is marked 与指定空场样本的变化区域重叠
            with its raw counts kept (without the sample: 原因待定); the mode 7
            take holds selected draws and is refused as a sample
  sampling  ReferenceQueueMiB=8, StageQueueMiB=3, ReferenceHeadFrames=6, 120
            frames with ":ref-stage": every main frame written; the opening
            kept whole; later references on the final grid and spread to the
            end of the take; every stage window paired with an interval
            reference on the same Present; thinned frames say *_sampled_out.
            The same take with ":ref-stage-burst" keeps the first frames
            until the budget runs out (first come, first served)
  faults    (S6c) fault injection, lab keys only, ":ref-stage" takes; the main
            take must stay complete with every frame written in each:
            busy      readbacks of frames 10..29 never finish: those windows
                      give up (*_readback_busy), later frames are captured
                      again (no slot leak)
            retry     every readback busy once per phase, the sampling budget of the
                      sampling launch: the openings are not shortened by the
                      retries (charged once, when accepted)
            memory    the periodic memory poll reports 0 bytes: the main take
                      refreshes on demand and completes
            disk      the disk holds only the main frames plus 1 MiB: every
                      main frame is written, the references yield
            disk2     main frames + interval references + 1 MiB: the stage
                      window yields before the interval (both: exact kept counts)
            memory-reclaim  TestMemoryCeilingMiB with room for every main frame but not
                      for the references: kept references are reclaimed, stage windows
                      past the opening first, newest first; the main take never starts
                      writing early (S6f)
            memory-spill  room for a third of the main frames: references are reclaimed
                      first, then the main take starts writing early and is complete
            write-fail  TestReferenceWriteFail on frame 5: its file, the rest of the pass,
                      its index fields, the stream stopping halfway through them (S8),
                      or its fields and then the removal of its files (S9b);
                      every main frame stays in the index (S6f)
  budget    ReferenceQueueMiB=1, ":ref-burst": references are skipped with reason
            reference_queue_limit while every main frame is still written
  off       the same take without ":ref" has no reference field or file; with
            --old-addon its index keys equal the old add-on's, and every frame of both
            takes decodes to one of the scene's same two alternating pictures; which one
            a slot holds depends on the phase, which a missed Present flips (S8)

Needs numpy (run with the build venv) and an x64 Native Tools prompt.
"""
import argparse
from contextlib import contextmanager
import hashlib
import json
import os
from pathlib import Path
import shutil
import struct
import subprocess
import sys
import time

import numpy as np

HERE = Path(__file__).resolve().parent
sys.path.insert(0, str(HERE.parent.parent))   # tools/graphics for compare_reference
import compare_reference as cr  # noqa: E402

WIDTH, HEIGHT, EDGE = 320, 180, 16
TOLERANCE = 0.002
REF_TILE = 4 + EDGE * EDGE * 12


def check(ok, message):
    if not ok:
        raise RuntimeError(str(message))


def digest(path):
    return hashlib.sha256(Path(path).read_bytes()).hexdigest()


def write_signal(path, text):
    pending = path.with_name(path.name + ".pending")
    pending.write_text(text, encoding="ascii")
    for attempt in range(50):   # the fixture may be reading the old file this instant
        try:
            pending.replace(path)
            return
        except PermissionError:
            time.sleep(.02)
    pending.replace(path)


def await_value(process, read, description, seconds=20):
    deadline = time.monotonic() + seconds
    while time.monotonic() < deadline:
        check(process.poll() is None, "Test window closed before " + description)
        try:
            result = read()
            if result is not None:
                return result
        except (FileNotFoundError, PermissionError, json.JSONDecodeError):
            pass
        time.sleep(.02)
    raise TimeoutError(description + " (see ReShade.log and stderr.txt in the session folder)")


class Session:
    def __init__(self, folder, process):
        self.folder, self.process, self.shot = folder, process, 1

    def mode(self, number):
        write_signal(self.folder / "mode.txt", str(number))
        await_value(self.process, lambda: True if (self.folder / "mode.ack").read_text() == str(number) else None,
                    "render mode " + str(number), 60)   # ReShade's own start-up once took 26 s

    def ready(self):
        def find():
            for marker in self.folder.glob("draws-*.json.ready.json"):
                item = json.loads(marker.read_bytes())
                if item.get("sessionShot") == self.shot:
                    return marker.with_name(marker.name.removesuffix(".ready.json")), item
        return await_value(self.process, find, "a new native ready marker")

    def request(self, mode, suffix, seconds=60):
        self.mode(mode)
        path, marker = self.ready()
        write_signal(Path(str(path) + ".arm"), marker["token"] + suffix)
        report = await_value(self.process, lambda: json.loads(path.read_bytes()), "the native report " + suffix, seconds)
        self.shot += 1
        return path, report, marker


@contextmanager
def launch(folder, executable, reshade, addon, extra_ini="", test_faults=False):
    folder.mkdir()
    for name in ("shaders", "cache", "temp"):
        (folder / name).mkdir()
    for source, dest in ((executable, "ffxiv_dx11.exe"), (HERE / "fixture.hlsl", "fixture.hlsl"),
                         (reshade, "dxgi.dll"), (addon, "FFxivGreenScreenDrawProbe.addon64")):
        shutil.copyfile(source, folder / dest)
    (folder / "ReShade.ini").write_text("[GENERAL]\nEffectSearchPaths=.\\shaders\nTextureSearchPaths=.\\shaders\n" +
        f"IntermediateCachePath={folder / 'cache'}\n" + "SkipLoadingDisabledEffects=1\n[OVERLAY]\nTutorialProgress=4\n",
        encoding="utf-8")
    (folder / "GreenScreenDrawProbe.lab.ini").write_text(
        f"[Capture]\nReportDirectory={folder}\nFanCast=1\nDrawPacket=0\n{extra_ini}", encoding="utf-8")
    env = os.environ.copy()
    env.pop("GREEN_SCREEN_DRAW_REPORT", None)
    env["TMP"] = env["TEMP"] = str(folder / "temp")
    # Fault injection keys work only in a process started with this flag (S6d).
    env.pop("GREEN_SCREEN_TEST_FAULTS", None)
    if test_faults:
        env["GREEN_SCREEN_TEST_FAULTS"] = "1"
    with (folder / "stdout.txt").open("w") as out, (folder / "stderr.txt").open("w") as err:
        proc = subprocess.Popen([str(folder / "ffxiv_dx11.exe")], cwd=folder, env=env, stdout=out, stderr=err,
                                creationflags=subprocess.CREATE_NO_WINDOW)
        try:
            yield Session(folder, proc)
        finally:
            (folder / "stop.flag").touch()
            try:
                proc.wait(timeout=10)
            except subprocess.TimeoutExpired:
                proc.terminate()
                proc.wait(timeout=5)
    check(proc.returncode == 0, (folder / "stderr.txt").read_text(errors="replace"))


def read_plane(path):
    data = np.frombuffer(Path(path).read_bytes(), np.float16).astype(np.float32)
    check(data.size == WIDTH * HEIGHT * 4, f"Unexpected plane size {path}")
    return data.reshape(HEIGHT, WIDTH, 4)[..., :3]


def decode_layers(path):
    """Main .fanop frame -> (gain, emission) as (H, W, 3) arrays."""
    data = Path(path).read_bytes()
    check(data[:8] == b"FANOP002", "Unexpected frame magic")
    w, h, edge, tiles, _, _ = struct.unpack_from("<6I", data, 8)
    check((w, h, edge) == (WIDTH, HEIGHT, EDGE) and len(data) == 32 + tiles * (4 + EDGE * EDGE * 16), "Bad frame")
    add = np.zeros((h, w, 3), np.float32)
    mul = np.ones((h, w, 3), np.float32)
    tiles_x = (w + EDGE - 1) // EDGE
    offset = 32
    for _ in range(tiles):
        (tile,) = struct.unpack_from("<I", data, offset)
        lanes = np.frombuffer(data, np.float16, EDGE * EDGE * 8, offset + 4).astype(np.float32).reshape(EDGE, EDGE, 8)
        offset += 4 + EDGE * EDGE * 16
        flags = lanes[..., 7].astype(np.uint8)
        control = lanes[..., 3:7].copy()
        for c in range(4):
            control[..., c] = np.where(flags & (1 << c), 1 - control[..., c], control[..., c])
        tx, ty = tile % tiles_x, tile // tiles_x
        ys, xs = slice(ty * EDGE, min(h, ty * EDGE + EDGE)), slice(tx * EDGE, min(w, tx * EDGE + EDGE))
        hh, ww = ys.stop - ys.start, xs.stop - xs.start
        add[ys, xs] = lanes[:hh, :ww, :3]
        mul[ys, xs] = control[:hh, :ww, 1:]
    return mul, add


def digest_layers(path):
    mul, add = decode_layers(path)
    return hashlib.sha256(mul.tobytes() + add.tobytes()).hexdigest()


def decode_reference(path, magic=b"FANREF01"):
    """.fanref / .fanstage -> (before, after, written mask, header)."""
    data = Path(path).read_bytes()
    check(data[:8] == magic, "Unexpected reference magic")
    w, h, edge, tiles, index, present = struct.unpack_from("<6I", data, 8)
    check((w, h, edge) == (WIDTH, HEIGHT, EDGE) and len(data) == 32 + tiles * REF_TILE, "Bad reference size")
    before = np.full((h, w, 3), np.nan, np.float32)
    after = np.full((h, w, 3), np.nan, np.float32)
    written = np.zeros((h, w), bool)
    tiles_x = (w + EDGE - 1) // EDGE
    offset = 32
    seen = set()
    for _ in range(tiles):
        (tile,) = struct.unpack_from("<I", data, offset)
        check(tile not in seen and tile < tiles_x * ((h + EDGE - 1) // EDGE), "Bad reference tile id")
        seen.add(tile)
        lanes = np.frombuffer(data, np.float16, EDGE * EDGE * 6, offset + 4).astype(np.float32).reshape(EDGE, EDGE, 6)
        offset += REF_TILE
        tx, ty = tile % tiles_x, tile // tiles_x
        ys, xs = slice(ty * EDGE, min(h, ty * EDGE + EDGE)), slice(tx * EDGE, min(w, tx * EDGE + EDGE))
        hh, ww = ys.stop - ys.start, xs.stop - xs.start
        before[ys, xs] = lanes[:hh, :ww, :3]
        after[ys, xs] = lanes[:hh, :ww, 3:]
        written[ys, xs] = True
    return before, after, written, {"tiles": tiles, "index": index, "present": present}


def identity_keys(session, with_ground=False):
    _, identity, _ = session.request(0, ":draw-identity", seconds=20)
    rows = {row["drawOrdinal"]: row for row in identity["events"] if "drawOrdinal" in row}
    crack, spark, smoke = rows[2]["genericDrawKey"], rows[3]["genericDrawKey"], rows[4]["genericDrawKey"]
    check(len({crack, spark, smoke}) == 3, "Generic keys collide")
    if with_ground:   # draw 1: the opaque ground, not blended, so never a rule C draw
        return rows[1]["genericDrawKey"], crack, smoke
    return crack, smoke


def check_reference_take(folder, index, truth_before, truths, mode, frames):
    check(index.get("status") == "complete", index.get("status"))
    check(index.get("referenceMode") == "selected_interval", index.get("referenceMode"))
    rows = index["frames"]
    check(len(rows) == frames, f"{len(rows)} frames")
    out = []
    for row in rows:
        check(row.get("referenceStatus") == "captured", (row["index"], row.get("referenceStatus"), row.get("referenceReason")))
        before, after, written, header = decode_reference(folder / row["referenceFile"])
        check(header["index"] == row["index"] and header["present"] == row["present"], "reference header disagrees")
        mul, add = decode_layers(folder / row["file"])
        variant = min(truths, key=lambda n: float(np.nanmax(np.abs(after - truths[n]))))
        truth_after = truths[variant]
        # bit-exact copies inside written tiles (the target is FP16 already)
        check(np.array_equal(before[written], truth_before[written]), f"frame {row['index']}: before differs")
        check(np.array_equal(after[written], truth_after[written]), f"frame {row['index']}: after differs")
        # tiles left out never change and carry no recorded contribution
        unwritten = ~written
        check(np.array_equal(truth_before[unwritten], truth_after[unwritten]), "a changed tile was left out")
        check(np.all(mul[unwritten] == 1) and np.all(add[unwritten] == 0), "a recorded tile was left out")
        out.append({"index": row["index"], "tiles": header["tiles"], "variant": variant,
                    "mul": mul, "add": add, "before": np.where(written[..., None], before, truth_before),
                    "after": np.where(written[..., None], after, truth_before)})
    return out


def check_window(folder, row, key, magic, before_truth, after_truths):
    """A captured window equals the truth planes inside its written tiles; tiles left out never change."""
    check(row.get(key + "Status") == "captured", (row["index"], row.get(key + "Status"), row.get(key + "Reason")))
    before, after, written, header = decode_reference(folder / row[key + "File"], magic)
    check(header["index"] == row["index"] and header["present"] == row["present"], key + " header disagrees")
    truth = min(after_truths, key=lambda t: float(np.nanmax(np.abs(after - t))))
    check(np.array_equal(before[written], before_truth[written]), f"frame {row['index']}: {key} before differs")
    check(np.array_equal(after[written], truth[written]), f"frame {row['index']}: {key} after differs")
    check(np.array_equal(before_truth[~written], truth[~written]), f"frame {row['index']}: a changed {key} tile was left out")
    return header["tiles"]


def stage_checks(session, keys, n, truth_before, truths, truth_spark, output):
    folder = session.folder
    out = {}
    full = list(truths.values())
    stage_magic = b"FANSTG01"

    # standard pass: the rule C window covers crack, spark and smoke
    stage_path, index, _ = session.request(0, f":generic-manual60:{n}:{keys}:ref-stage")
    check(index.get("status") == "complete", index.get("status"))
    check(index.get("stageMode") == "rule_c_blended_full_target_rgba16f", index.get("stageMode"))
    check_reference_take(folder, index, truth_before, truths, 0, n)
    tiles = sorted({check_window(folder, r, "stage", stage_magic, truth_before, full) for r in index["frames"]})
    out["stage"] = {"frames": len(index["frames"]), "tiles": tiles, "counts": index.get("stageCounts"),
                    "peakQueueBytes": index.get("referencePeakQueueBytes")}

    # A -> B -> A with a blended draw into a same-size, same-format target B
    _, index, _ = session.request(6, f":generic-manual60:{n}:{keys}:ref-stage")
    check(index.get("status") == "complete", index.get("status"))
    check_reference_take(folder, index, truth_before, truths, 6, n)
    stage_rows = {(r.get("stageStatus"), r.get("stageReason")) for r in index["frames"]}
    check(stage_rows == {("incomparable", "stage_multiple_targets")}, stage_rows)
    check(all("stageFile" not in r for r in index["frames"]), "a stage file in A-B-A")
    out["stageAbba"] = {"frames": len(index["frames"]), "stage": sorted(stage_rows),
                        "interval": sorted({r.get("referenceStatus") for r in index["frames"]})}

    # frames with only the unselected spark: no interval, but a stage window
    glow_path, index, _ = session.request(7, f":generic-manual60:{n}:{keys}:ref-stage")
    check(index.get("status") == "complete", index.get("status"))
    glow = [r for r in index["frames"] if r.get("referenceStatus") == "no_selection"]
    check(len(glow) >= 2, f"only {len(glow)} spark-only frames")
    spark_box = cr.bbox(np.abs(truth_spark - truth_before).max(axis=-1) > 0)
    for r in glow:
        check(check_window(folder, r, "stage", stage_magic, truth_before, [truth_spark]) > 0, "empty stage window")
    for r in index["frames"]:
        if r not in glow:
            check(r.get("referenceStatus") == "captured", (r["index"], r.get("referenceStatus")))
            check_window(folder, r, "stage", stage_magic, truth_before, full)
    frames = cr.load_index(glow_path)
    glow_control, glow_record = cr.load_index(glow_path, with_record=True)
    refused, refusal = cr.empty_mask(glow_control, glow_record, (WIDTH, HEIGHT))
    check(refused is None and "选中的绘制" in refusal, refusal)
    summary, rows = cr.compare_sequence(frames)
    glow_rows = [row for row in rows if row["index"] in {r["index"] for r in glow}]
    check(all(row["status"] == "compared" and "interval" not in row["references"] and
              row["references"]["stage"]["classes"]["missing"]["pixels"] > 0 for row in glow_rows),
          "the spark-only frames were not found through the stage window")
    out["stageGlow"] = {"frames": len(index["frames"]), "sparkOnlyFrames": [r["index"] for r in glow],
                        "sparkBox": spark_box, "noReference": summary["noReference"]}

    # confirmed empty-scene control at the same camera position
    empty_path, index, _ = session.request(8, f":generic-manual60:{n}:{keys}:ref-stage")
    check(index.get("status") == "complete", index.get("status"))
    check({r.get("referenceStatus") for r in index["frames"]} == {"no_selection"}, "a selected draw in the empty take")
    for r in index["frames"]:
        check_window(folder, r, "stage", stage_magic, truth_before, [truth_spark])
    # Without a selected draw the plates are stale: only real changes keep a tile (S6c, M01).
    spark_tiles = int(np.unique((np.argwhere(np.abs(truth_spark - truth_before).max(axis=-1) > 0) // 16), axis=0).shape[0])
    empty_tiles = sorted({r["stageTiles"] for r in index["frames"]})
    check(max(empty_tiles) <= spark_tiles, (empty_tiles, spark_tiles))
    control, control_record = cr.load_index(empty_path, with_record=True)
    empty, why = cr.empty_mask(control, control_record, (WIDTH, HEIGHT))
    check(empty is not None, why)
    frames = cr.load_index(stage_path)
    plain_summary, rows = cr.compare_sequence(frames)
    plain = {c["cause"] for row in rows for c in row["causes"]}
    raw = {r["index"]: {k: v["badPixels"] for k, v in r["references"].items()} for r in rows}
    summary, rows = cr.compare_sequence(frames, empty=empty)
    labelled = {c["cause"] for row in rows for c in row["causes"]}
    check(plain == {"原因待定"}, plain)
    check(labelled == {"原因待定"}, labelled)
    check(all("与指定空场样本的变化区域重叠" in r["verdict"] and "未解释差异" in r["verdict"] for r in rows), "overlap note")
    check(summary["framesWithDifferences"] == plain_summary["framesWithDifferences"], "the sample hid a difference")
    for r in rows:
        for kind, result in r["references"].items():
            check(result["emptyOverlap"]["raw"] == raw[r["index"]][kind] == result["badPixels"], "raw counts changed")
    cr.write_report(frames[:4], *cr.compare_sequence(frames[:4], empty=empty), output / "report-stage-empty", empty=empty)
    out["empty"] = {"frames": len(index["frames"]), "maskPixels": empty["pixels"], "stageTiles": empty_tiles,
                    "sparkTiles": spark_tiles, "causesWithout": sorted(plain),
                    "causesWith": sorted(labelled), "glowTakeRefused": refusal,
                    "framesWithDifferences": len(summary["framesWithDifferences"])}
    return out


def sampling_checks(session, keys, n, head):
    folder = session.folder
    out = {}
    _, index, _ = session.request(0, f":generic-manual60:{n}:{keys}:ref-stage", seconds=120)
    check(index.get("status") == "complete", index.get("status"))
    rows = index["frames"]
    check(len(rows) == n and all((folder / r["file"]).is_file() for r in rows), "a main frame is missing")
    check(index.get("referenceSampling") == "head_then_doubling", index.get("referenceSampling"))
    stride, stage_stride = index["referenceFinalStride"], index["stageFinalStride"]
    interval = [r["index"] for r in rows if "referenceFile" in r]
    stage = [r["index"] for r in rows if "stageFile" in r]
    power = lambda v: v > 0 and v & (v - 1) == 0
    check(stride > 1 and power(stride) and power(stage_stride) and stage_stride >= stride, (stride, stage_stride))
    interval_head, stage_head = index["referenceIntervalHead"], index["stageHead"]
    check(0 < stage_head <= interval_head <= head, (stage_head, interval_head, head))
    check(all(i in interval for i in range(interval_head)), f"the opening was thinned: {interval[:head]}")
    check(all(i in stage for i in range(stage_head)), f"the stage opening was thinned: {stage[:head]}")
    # Grid origin at frame 0 (S6c): no gap between a window's opening and its grid.
    check(all(i < interval_head or i % stride == 0 for i in interval), "an interval reference is off the grid")
    check(all(i < stage_head or i % stage_stride == 0 for i in stage), "a stage window is off the grid")
    # The interval has priority in the shared budget (S6c, I02): once it fills the budget the stage
    # window only gets room after the interval grid doubles, so late stage coverage is not guaranteed.
    check(any(i >= head for i in stage), f"no stage window after the opening: {stage}")
    # Planned stage samples lie on the interval grid; actual pairs are checked per Present.
    check(set(stage) <= set(interval), "a stage window without an interval reference on the same Present")
    check(max(interval) >= n - stride, f"the tail is not covered: last {max(interval)} of {n}, stride {stride}")
    reasons = sorted({(r["referenceStatus"], r["referenceReason"]) for r in rows if "referenceFile" not in r})
    check(("skipped", "reference_sampled_out") in reasons, reasons)
    stage_reasons = sorted({(r["stageStatus"], r["stageReason"]) for r in rows if "stageFile" not in r})
    # The stage window is capped at a quarter of the reference budget whatever the profile asks (S6c, I04).
    check(index["stageQueueBytes"] == 2 << 20, index["stageQueueBytes"])
    check(index["referencePeakQueueBytes"] <= 8 << 20 and index["stagePeakQueueBytes"] <= 2 << 20,
          (index["referencePeakQueueBytes"], index["stagePeakQueueBytes"]))
    gaps = [b - a for a, b in zip(interval, interval[1:])]
    out["sampled"] = {"interval": len(interval), "stage": len(stage), "pairs": len(set(stage) & set(interval)),
                      "intervalFrames": interval, "stageFrames": stage,
                      "intervalHead": interval_head, "stageHead": stage_head,
                      "stride": stride, "stageStride": stage_stride, "maxGapFrames": max(gaps),
                      "lastInterval": max(interval), "lastStage": max(stage), "thinned": index["referenceThinned"],
                      "intervalReasons": reasons, "stageReasons": stage_reasons}

    _, index, _ = session.request(0, f":generic-manual60:{n}:{keys}:ref-stage-burst", seconds=120)
    check(index.get("status") == "complete" and len(index["frames"]) == n, index.get("status"))
    check(index.get("referenceSampling") == "continuous", index.get("referenceSampling"))
    burst = [r["index"] for r in index["frames"] if "referenceFile" in r]
    run = next((k for k in range(len(burst)) if burst[k] != k), len(burst))
    # A frame retired after recording, once the writer has drained the queue, may fit again.
    check(run >= 6 and len(burst) < n, f"continuous references do not start as one run: {burst}")
    check(all(r["referenceReason"] in ("reference_queue_limit", "reference_readback_busy")
              for r in index["frames"] if "referenceFile" not in r), "a continuous take skipped for another reason")
    out["continuous"] = {"interval": len(burst), "leadingRun": run, "afterRun": burst[run:],
                         "stage": sum("stageFile" in r for r in index["frames"])}
    return out


def complete_take(session, index, n):
    check(index.get("status") == "complete", (index.get("status"), index.get("fault")))
    rows = index["frames"]
    check(len(rows) == n and [r["index"] for r in rows] == list(range(n)), "a main frame is missing")
    check(all((session.folder / r["file"]).is_file() for r in rows), "a main frame file is missing")
    return rows


def fault_checks(output, exe, args, sampled):
    out = {}
    n = 48
    with launch(output / "faults-busy", exe, args.reshade, args.addon, "TestReferenceBusy=3,10,20,0\n", test_faults=True) as session:
        crack, smoke = identity_keys(session)
        _, index, _ = session.request(0, f":generic-manual60:{n}:{crack},{smoke}:ref-stage", seconds=120)
        rows = complete_take(session, index, n)
        check("busy:3,10,20,0" in index.get("testFaults", ""), index.get("testFaults"))
        stuck = [r for r in rows if 10 <= r["index"] < 30]
        # Stuck readbacks hold their ring slots until they give up, so some frames find the ring full.
        reasons = sorted({(r["referenceReason"], r["stageReason"]) for r in stuck})
        check(all(i in ("reference_readback_busy", "reference_ring_full") and j in ("stage_readback_busy", "stage_ring_full")
                  for i, j in reasons) and ("reference_readback_busy", "stage_readback_busy") in reasons, reasons)
        later = [r["index"] for r in rows if r["index"] >= 30 and "referenceFile" in r and "stageFile" in r]
        check(len(later) >= 10, f"references did not come back after the stuck readbacks: {later}")
        out["busy"] = {"frames": len(rows), "stuckFrames": len(stuck), "reasons": reasons, "capturedAfter": len(later),
                       "missedSlots": index["sampleGrid"]["missedSlots"]}

    # Only the stage window's pixel readback stuck (the interval reads back normally).
    with launch(output / "faults-busy-pixel", exe, args.reshade, args.addon, "TestReferenceBusy=2,10,20,0,2\n",
                test_faults=True) as session:
        crack, smoke = identity_keys(session)
        _, index, _ = session.request(0, f":generic-manual60:{n}:{crack},{smoke}:ref-stage", seconds=120)
        rows = complete_take(session, index, n)
        stuck = [r for r in rows if 10 <= r["index"] < 30]
        check(all(r["stageReason"] in ("stage_readback_busy", "stage_ring_full") for r in stuck),
              sorted({r["stageReason"] for r in stuck}))
        kept = sum("referenceFile" in r for r in stuck)
        # S6e: only the stage pixels are stuck, so every interval of those frames is kept.
        check(kept == len(stuck) == 20, f"interval references lost while only the stage pixels were stuck: {kept}")
        later = [r["index"] for r in rows if r["index"] >= 34 and "stageFile" in r]
        check(len(later) >= 10, later)
        out["busyStagePixels"] = {"frames": len(rows), "intervalKeptWhileStuck": kept, "stageAfter": len(later)}

    with launch(output / "faults-retry", exe, args.reshade, args.addon,
                "ReferenceQueueMiB=8\nStageQueueMiB=3\nReferenceHeadFrames=6\nTestReferenceBusy=3,0,120,1\n",
                test_faults=True) as session:
        crack, smoke = identity_keys(session)
        _, index, _ = session.request(0, f":generic-manual60:120:{crack},{smoke}:ref-stage", seconds=120)
        rows = complete_take(session, index, 120)
        heads = (index["referenceIntervalHead"], index["stageHead"])
        prefix = lambda key: next((k for k in range(len(rows)) if key not in rows[k]), len(rows))
        gave_up = sum(r.get("referenceReason") == "reference_readback_busy" or
                      r.get("stageReason") == "stage_readback_busy" for r in rows)
        # Retries never shorten an opening: it is charged once, when a reference is accepted.
        check(heads[0] >= sampled["intervalHead"] and heads[1] >= sampled["stageHead"],
              (heads, sampled["intervalHead"], sampled["stageHead"]))
        # The boundary is what the budget protects; the actual prefix also depends on
        # readbacks that gave up (reported, not asserted).
        # One busy try per readback phase, then success: the interval opening is kept whole.
        check(prefix("referenceFile") >= sampled["intervalHead"],
              (prefix("referenceFile"), sampled["intervalHead"]))
        # S6e: with one busy try per phase nothing gives up, and the stage opening is whole too.
        check(gave_up == 0 and prefix("stageFile") >= sampled["stageHead"],
              (gave_up, prefix("stageFile"), sampled["stageHead"]))
        out["retry"] = {"intervalHead": heads[0], "stageHead": heads[1],
                        "baseline": [sampled["intervalHead"], sampled["stageHead"]], "gaveUp": gave_up,
                        "intervalPrefix": prefix("referenceFile"), "stagePrefix": prefix("stageFile"),
                        "intervalOpening": [r["index"] for r in rows if "referenceFile" in r and r["index"] < heads[0]],
                        "stageOpening": [r["index"] for r in rows if "stageFile" in r and r["index"] < heads[1]]}

    with launch(output / "faults-memory", exe, args.reshade, args.addon, "TestStaleMemory=1\n", test_faults=True) as session:
        crack, smoke = identity_keys(session)
        _, index, _ = session.request(0, f":generic-manual60:{n}:{crack},{smoke}:ref-stage", seconds=120)
        rows = complete_take(session, index, n)
        # A stale poll is refreshed on demand: the take does not spill (S6e).
        check(not index.get("spillReason"), index.get("spillReason"))
        out["memory"] = {"frames": len(rows), "interval": sum("referenceFile" in r for r in rows),
                         "stage": sum("stageFile" in r for r in rows), "testFaults": index.get("testFaults"),
                         "spillReason": index.get("spillReason")}

    # Disk: the sizes of this deterministic scene first, then nearly full disks.
    with launch(output / "faults-size", exe, args.reshade, args.addon) as session:
        crack, smoke = identity_keys(session)
        _, index, _ = session.request(0, f":generic-manual60:24:{crack},{smoke}:ref-stage", seconds=120)
        rows = complete_take(session, index, 24)
        bytes_of = lambda key: sum(r.get(key, 0) for r in rows)
        raw = {"main": bytes_of("bytes"), "references": bytes_of("referenceBytes") + bytes_of("stageBytes")}
        cluster = lambda b: -(-b // 4096) * 4096
        main = sum(cluster(r["bytes"]) for r in rows)
        interval = sum(cluster(r.get("referenceBytes", 0)) for r in rows if "referenceFile" in r)
        # The scene alternates two pictures; which one a frame shows depends on the launch.
        # Each picture has one main, interval and stage size (S8): map them by the main size.
        sizes_of = {r["bytes"]: (cluster(r["referenceBytes"]), cluster(r["stageBytes"])) for r in rows}

    def expected_kept(headroom, taken):
        """What the writer keeps on a disk with `headroom` MiB (S6e, exact): main frames first,
        then every interval in frame order, then every stage window, each only if it fits
        with the 4 MiB index reserve left over (greedy, skipping what does not fit). The
        sizes are those of the pictures this take recorded (S8)."""
        room = (headroom << 20) - sum(cluster(r["bytes"]) for r in taken)
        kept = []
        for sizes in ([sizes_of[r["bytes"]][0] for r in taken], [sizes_of[r["bytes"]][1] for r in taken]):
            count = 0
            for size in sizes:
                if room >= size + index_room:
                    room -= size
                    count += 1
            kept.append(count)
        return kept
    mib = lambda b: -(-b // (1 << 20))
    index_room = 4 << 20   # the writer keeps 4 MiB for the take's index
    for name, headroom in (("disk", mib(main + index_room) + 1), ("disk2", mib(main + index_room + interval) + 1)):
        with launch(output / f"faults-{name}", exe, args.reshade, args.addon, f"TestDiskHeadroomMiB={headroom}\n",
                    test_faults=True) as session:
            crack, smoke = identity_keys(session)
            _, index, _ = session.request(0, f":generic-manual60:24:{crack},{smoke}:ref-stage", seconds=120)
            rows = complete_take(session, index, 24)
            disk = lambda key, reason: sum(r.get(key) == reason for r in rows)
            kept = (sum("referenceFile" in r for r in rows), sum("stageFile" in r for r in rows))
            own = sum(cluster(r["bytes"]) for r in rows)   # this take's, not the size run's (S9b)
            out[name] = {"headroomMiB": headroom, "mainBytes": own, "intervalKept": kept[0], "stageKept": kept[1],
                         "intervalDisk": disk("referenceReason", "reference_disk_reserve"),
                         "stageDisk": disk("stageReason", "stage_disk_reserve")}
            out[name]["expectedKept"] = expected_kept(headroom, rows)
            check(out[name]["stageDisk"] > 0, out[name])
            check(list(kept) == out[name]["expectedKept"], out[name])
            if name == "disk2":
                # References go to disk after every main frame, all intervals before any stage
                # window (S6d): with room for main + interval references, every interval is kept.
                check(kept[0] == 24 and out[name]["intervalDisk"] == 0, out[name])
    # A lab profile with a fault key, in a process without the flag: ignored, no mark, normal take.
    with launch(output / "faults-ignored", exe, args.reshade, args.addon,
                "TestDiskHeadroomMiB=1\nTestMemoryCeilingMiB=abc\nTestReferenceBusy=,,\nTestStaleMemory=x\n") as session:
        crack, smoke = identity_keys(session)
        path, index, marker = session.request(0, f":generic-manual60:24:{crack},{smoke}", seconds=120)
        complete_take(session, index, 24)
        check(marker.get("testFaultsIgnored") is True and marker.get("testFaultsActive") is False, marker)
        check("testFaults" not in index, index.get("testFaults"))
        out["ignored"] = {"frames": len(index["frames"]), "readyIgnored": marker.get("testFaultsIgnored")}

    # Rule C containment (S6d): the opaque ground (draw 1, not blended) selected with
    # crack and smoke; the stage window starts at draw 2, so it does not hold the selection.
    with launch(output / "faults-containment", exe, args.reshade, args.addon) as session:
        ground, crack, smoke = identity_keys(session, with_ground=True)
        _, index, _ = session.request(0, f":generic-manual60:24:{ground},{crack},{smoke}:ref-stage", seconds=120)
        rows = complete_take(session, index, 24)
        reasons = sorted({(r.get("stageStatus"), r.get("stageReason")) for r in rows})
        check(reasons == [("incomparable", "stage_does_not_contain_selection")], reasons)
        out["containment"] = {"frames": len(rows), "stage": reasons,
                              "interval": sorted({r.get("referenceStatus") for r in rows})}
        # The interval reference is unaffected by the stage window's refusal (S6e).
        check(sum("referenceFile" in r for r in rows) == 24, out["containment"])

    # Low memory (S6f): 120 frames with an opening of 6, so all four classes exist.
    n, head = 120, 6
    largest = 32 + ((WIDTH + 15) // 16) * ((HEIGHT + 15) // 16) * (4 + EDGE * EDGE * 16)
    main, references = raw["main"] * n // 24, raw["references"] * n // 24
    for name, ceiling in (("memoryReclaim", mib(main + 3 * largest + references // 8)), ("memorySpill", mib(main // 3))):
        folder = output / ("faults-memory-" + name[6:].lower())
        with launch(folder, exe, args.reshade, args.addon,
                    f"ReferenceHeadFrames={head}\nTestMemoryCeilingMiB={ceiling}\n", test_faults=True) as session:
            crack, smoke = identity_keys(session)
            _, index, _ = session.request(0, f":generic-manual60:{n}:{crack},{smoke}:ref-stage", seconds=120)
            rows = complete_take(session, index, n)
            check(f"memory_ceiling_mib:{ceiling}" in index.get("testFaults", ""), index.get("testFaults"))
            kept = {k: [r["index"] for r in rows if k + "File" in r] for k in ("reference", "stage")}
            given = {k: [r["index"] for r in rows if r.get(k + "Reason") == k + "_memory_reclaimed"] for k in kept}
            item = out[name] = {
                "ceilingMiB": ceiling, "frames": len(rows), "writerMode": index["writerMode"],
                "reclaimPresent": index["referenceReclaimPresent"], "spillPresent": index["spillStartedPresent"],
                "spillReason": index["spillReason"], "reclaimedWindows": index["referenceReclaimedWindows"],
                "reclaimedBytes": index["referenceReclaimedBytes"], "kept": kept,
                "reclaimed": {k: len(v) for k, v in given.items()},
                "otherReasons": sorted({r[k + "Reason"] for r in rows for k in kept} - {""})}
            check(item["reclaimPresent"] > 0 and item["reclaimedBytes"] > 0, item)
            check(item["reclaimedWindows"] == sum(map(len, given.values())), item)
            if name == "memoryReclaim":
                check(item["spillPresent"] == 0 and item["writerMode"] == "deferred_burst", item)
                # Interval references were needed too, so no stage window past the opening is left;
                # neither opening was touched, and what is left is the older part. The last frames
                # are retired after recording ended: no room has to be held for later ones.
                stages = [i for i in kept["stage"] if i < n - 4]
                check(given["reference"] and stages == list(range(head)), item)
                run = next((k for k, v in enumerate(kept["reference"]) if v != k), len(kept["reference"]))
                check(run >= head and max(kept["reference"][:run]) < min(given["reference"]), item)
            else:
                check(item["reclaimPresent"] <= item["spillPresent"] and
                      item["spillReason"] == "system_memory_reserve", item)

    # Publication failures (S6f): whatever breaks, the main frames keep their entries, in order.
    out["writeFail"] = {}
    for kind, label in ((1, "file"), (2, "pass"), (3, "fields"), (4, "fieldsStream"), (5, "fieldsCleanup")):
        with launch(output / f"faults-write-{label}", exe, args.reshade, args.addon,
                    f"TestReferenceWriteFail=5,{kind}\n", test_faults=True) as session:
            crack, smoke = identity_keys(session)
            path, index, _ = session.request(0, f":generic-manual60:24:{crack},{smoke}:ref-stage", seconds=120)
            rows = complete_take(session, index, 24)
            got = [(r.get("referenceStatus"), r.get("referenceReason"), r.get("stageStatus")) for r in rows]
            good = ("captured", "", "captured")
            if label == "file":
                expected = [good] * 5 + [("write_failed", "reference_write_exception", "captured")] + [good] * 18
            elif label == "pass":
                expected = [("captured", "", "write_failed")] * 5 + \
                           [("write_failed", "reference_publish_stopped", "write_failed")] * 19
            else:
                expected = [good] * 5 + [(None, None, None)] + [good] * 18
            check(got == expected, (label, got))
            if label.startswith("fields"):
                # S8: the frame without fields counts as failed, and its files are gone (astra M01).
                counts = (index["referenceCounts"], index["stageCounts"])
                check(all(c["captured"] == 23 and c["write_failed"] == 1 for c in counts), (label, counts))
                orphans = [x for x in (".fanref", ".fanstage") if Path(f"{path}.frame-5{x}").exists()]
                # S9b: files that cannot be removed stay, and cost no main frame its entry.
                check(orphans == ([".fanref", ".fanstage"] if label == "fieldsCleanup" else []), (label, orphans))
            summary, _ = cr.compare_sequence(cr.load_index(path))
            missing = [m["index"] for m in summary["referenceMissing"]]
            check(5 in missing or label == "file", (label, missing))   # "file" still has its stage window
            out["writeFail"][label] = {"frames": len(rows), "compared": summary["compared"], "missing": missing}
    return out


def main():
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("output", type=Path)
    parser.add_argument("--reshade", required=True, type=Path)
    parser.add_argument("--addon", required=True, type=Path)
    parser.add_argument("--old-addon", type=Path, help="0.7.x add-on for the reference-off comparison")
    parser.add_argument("--frames", type=int, default=24)
    args = parser.parse_args()
    compiler = shutil.which("cl.exe")
    check(compiler is not None, "Run from an x64 Native Tools Command Prompt")
    output = args.output.resolve()
    output.mkdir(parents=True, exist_ok=False)
    build = output / "build"
    build.mkdir()
    exe = build / "fixture.exe"
    subprocess.run([compiler, "/nologo", "/std:c++17", "/EHsc", "/O2", "/W4", "/utf-8", str(HERE / "fixture.cpp"),
                    "/link", "d3d11.lib", "dxgi.lib", "user32.lib", "d3dcompiler.lib", "/out:" + str(exe)],
                   cwd=build, check=True, stdout=subprocess.DEVNULL)
    results = {"schema": "reference-capture-hardware-fixture-v1", "addonSha256": digest(args.addon)}
    n = args.frames

    with launch(output / "session", exe, args.reshade, args.addon) as session:
        folder = session.folder
        _, marker = session.ready()
        check(marker.get("referenceSupported") is True, marker)
        crack, smoke = identity_keys(session)
        keys = f"{crack},{smoke}"
        truth_before = read_plane(folder / "truth-before.rgba16f")
        truths = {v: read_plane(folder / f"truth-after-{v}.rgba16f") for v in (3, 6)}
        truth_spark = read_plane(folder / "truth-spark.rgba16f")

        # ref: standard pass, unselected spark between the selected draws
        _, index, _ = session.request(0, f":generic-manual60:{n}:{keys}:ref")
        frames = check_reference_take(folder, index, truth_before, truths, 0, n)
        inputs = [cr.FrameInput(index=f["index"], gain=f["mul"], emission=f["add"], interval=(f["before"], f["after"]))
                  for f in frames]
        summary, rows = cr.compare_sequence(inputs)
        spark = None
        worst_outside = 0.0
        for f, row in zip(frames, rows):
            result = row["references"]["interval"]
            check(result["badPixels"] > 0, f"frame {f['index']}: the unselected spark was not found")
            check(row["causes"][0]["cause"] == "原因待定", row["causes"])
            masks, error, _, _ = cr.classify(f["before"], f["after"], f["mul"], f["add"])
            bad = masks["missing"] | masks["extra"] | masks["mismatch"]
            spark = cr.bbox(bad) if spark is None else spark
            worst_outside = max(worst_outside, float(error[~cr.dilate(bad, 1)].max()))
        check(worst_outside < TOLERANCE, f"recompose error outside the spark {worst_outside}")
        results["ref"] = {"frames": len(frames), "variants": sorted({f["variant"] for f in frames}),
                          "tiles": sorted({f["tiles"] for f in frames}), "sparkBox": spark,
                          "maxErrorOutsideSpark": worst_outside, "peakQueueBytes": index.get("referencePeakQueueBytes"),
                          "counts": index.get("referenceCounts")}
        cr.write_report(inputs[:4], *cr.compare_sequence(inputs[:4]), output / "report-ref")

        for mode, name in ((2, "switch"), (3, "clear"), (4, "present")):
            _, index, _ = session.request(mode, f":generic-manual60:{n}:{keys}:ref")
            frames = check_reference_take(folder, index, truth_before, truths, mode, n)
            results[name] = {"frames": len(frames), "tiles": sorted({f["tiles"] for f in frames})}

        _, index, _ = session.request(5, f":generic-manual60:{n}:{keys}:ref")
        check(index.get("status") == "operation_multiple_render_targets", index.get("status"))
        results["abba"] = {"status": index.get("status"), "frames": len(index.get("frames", [])),
                           "statuses": sorted({r.get("referenceStatus") for r in index.get("frames", [])})}

        results.update(stage_checks(session, keys, n, truth_before, truths, truth_spark, output))

        # off: the same take without ":ref"
        off_path, off, _ = session.request(0, f":generic-manual60:{n}:{keys}")
        check(off.get("status") == "complete", off.get("status"))
        check(not any(k.startswith("reference") for k in off), [k for k in off if k.startswith("reference")])
        check(not any(k.startswith("reference") for r in off["frames"] for k in r), "reference field in an off take")
        check(not list(folder.glob(off_path.name + ".frame-*.fanref")), "an off take wrote .fanref files")
        results["off"] = {"frames": len(off["frames"]), "indexKeys": sorted(off),
                          "frameKeys": sorted(off["frames"][0])}
        off_slots = {r["scheduleSlot"]: digest_layers(folder / r["file"]) for r in off["frames"]}

    with launch(output / "sampling", exe, args.reshade, args.addon,
                "ReferenceQueueMiB=8\nStageQueueMiB=3\nReferenceHeadFrames=6\n") as session:
        crack, smoke = identity_keys(session)
        results["sampling"] = sampling_checks(session, f"{crack},{smoke}", 120, 6)

    results["faults"] = fault_checks(output, exe, args, results["sampling"]["sampled"])

    with launch(output / "budget", exe, args.reshade, args.addon, "ReferenceQueueMiB=1\n") as session:
        folder = session.folder
        crack, smoke = identity_keys(session)
        # Continuous (first come, first served): exercises the queue-limit yield path.
        _, index, _ = session.request(0, f":generic-manual60:{n}:{crack},{smoke}:ref-burst")
        check(index.get("status") == "complete", index.get("status"))
        statuses = [(r.get("referenceStatus"), r.get("referenceReason")) for r in index["frames"]]
        check(len(index["frames"]) == n and all((folder / r["file"]).is_file() for r in index["frames"]),
              "a main frame is missing under the reference budget")
        check(("skipped", "reference_queue_limit") in statuses, statuses)
        check(index["referencePeakQueueBytes"] <= 1024 * 1024, index["referencePeakQueueBytes"])
        results["budget"] = {"frames": len(statuses), "captured": statuses.count(("captured", "")),
                             "skippedQueueLimit": statuses.count(("skipped", "reference_queue_limit")),
                             "peakQueueBytes": index["referencePeakQueueBytes"], "queueBytes": index["referenceQueueBytes"]}

    if args.old_addon:
        with launch(output / "old", exe, args.reshade, args.old_addon.resolve(strict=True)) as session:
            folder = session.folder
            crack, smoke = identity_keys(session)
            _, old, _ = session.request(0, f":generic-manual60:{n}:{crack},{smoke}")
            check(old.get("status") == "complete", old.get("status"))
            check(sorted(old) == results["off"]["indexKeys"], (sorted(old), results["off"]["indexKeys"]))
            check(sorted(old["frames"][0]) == results["off"]["frameKeys"], "frame keys differ from the old add-on")
            # Over the whole take (S6f, S8). The scene alternates two pictures per Present and
            # the 60 Hz grid is not tied to that parity: a Present missed during a take flips
            # the phase, so slot by slot the takes agree or hold the other picture, in runs.
            # What is proven: every frame of both takes is one of the same two pictures,
            # decoded byte for byte, and both pictures occur in both takes.
            old_slots = {r["scheduleSlot"]: digest_layers(folder / r["file"]) for r in old["frames"]}
            common = sorted(set(off_slots) & set(old_slots))
            check(len(common) >= n * 3 // 4, (sorted(off_slots), sorted(old_slots)))
            pictures = set(off_slots.values())
            check(len(pictures) == 2 and set(old_slots.values()) == pictures,
                  "the two takes do not hold the same two pictures")
            same = sum(off_slots[k] == old_slots[k] for k in common)
            span = lambda slots: [k for k in range(min(slots), max(slots) + 1) if k not in slots]
            results["offVsOld"] = {"indexKeysEqual": True, "frameKeysEqual": True, "commonSlots": len(common),
                                   "samePictureSlots": same, "otherPictureSlots": len(common) - same,
                                   "picturesEqual": True,
                                   "missedSlots": {"new": span(off_slots), "old": span(old_slots)},
                                   "oldAddonSha256": digest(args.old_addon)}

    results["adapter"] = (output / "session" / "stdout.txt").read_text(errors="replace").strip()
    (output / "results.json").write_text(json.dumps(results, indent=1, ensure_ascii=False) + "\n", encoding="utf-8")
    print(json.dumps(results, indent=1, ensure_ascii=False))


if __name__ == "__main__":
    main()
