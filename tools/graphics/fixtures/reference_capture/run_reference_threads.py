"""Two threads on one immediate context against the same-frame reference (S6f).

The game draws on one thread and presents on another, so the reference callbacks,
the draw callbacks and Present can meet. Each scenario runs in its own process
(fixture modes 9-12); TestPause widens one gap of the locking protocol so the
threads meet there every time instead of by luck. A lock-order inversion shows
as a report that never arrives.

  control   the same second thread without a reference: the take completes, so a hang
            below is the reference's and not the host's
  gap       the other thread clears the target while Present has released the gate
            and not yet locked the context itself: no window called captured may
            show the clear. Reports how long the clears waited and how many
            windows were refused
  hammer    clears and copies on the other thread during the whole take, without a
            pause and with each reference callback paused: no hang, every main frame
            identical to a quiet take, every captured window equal to the truth
  resize    the swapchain is resized during such a take: the take ends with its
            index, and the next take in the same process is complete
  fresh     the application releases its target before Present, so the recorder
            holds the last reference: no hang

--expect-failures reports every scenario instead of stopping (used once on the
S6e locking to show that these scenarios find its faults).
Needs numpy and an x64 Native Tools prompt, like run_reference.py.
"""
import argparse
import json
from pathlib import Path
import shutil
import subprocess
import sys
import time

import numpy as np

import run_reference as rr

check = rr.check
CROSS = "cross_thread_event"
DURING = "mutation_during_present"


def truth_planes(folder):
    return (rr.read_plane(folder / "truth-before.rgba16f"),
            [rr.read_plane(folder / f"truth-after-{v}.rgba16f") for v in (3, 6)])


def windows(folder, rows, before, after):
    """Outcome counts per window; a captured one must equal the truth planes."""
    out, wrong = {}, []
    for key, magic in (("reference", b"FANREF01"), ("stage", b"FANSTG01")):
        counts = {}
        for row in rows:
            status = row.get(key + "Status")
            if status == "captured":
                try:
                    rr.check_window(folder, row, key, magic, before, after)
                except RuntimeError as error:
                    wrong.append(str(error))
            name = status + (":" + row[key + "Reason"] if row.get(key + "Reason") else "")
            counts[name] = counts.get(name, 0) + 1
        out[key] = counts
    check(not wrong, f"{len(wrong)} windows called captured hold a wrong picture, first: {wrong[:1]}; {out}")
    return out


def scenario(args, exe, name, mode, pause, n, suffix=":ref-stage"):
    folder = args.output / name
    extra = f"TestPause={pause[0]},{pause[1]}\n" if pause else ""
    with rr.launch(folder, exe, args.reshade, args.addon, extra, test_faults=bool(pause)) as session:
        crack, smoke = rr.identity_keys(session)
        before, after = truth_planes(folder)
        keys = f"{crack},{smoke}"
        _, quiet, _ = session.request(0, f":generic-manual60:24:{keys}", seconds=40)
        known = {rr.digest_layers(folder / r["file"]) for r in rr.complete_take(session, quiet, 24)}
        if mode == 11:
            session.mode(mode)
            path, marker = session.ready()
            rr.write_signal(Path(str(path) + ".arm"), marker["token"] + f":generic-manual60:360:{keys}{suffix}")
            started = Path(str(path) + ".recording.json")
            rr.await_value(session.process, lambda: True if started.exists() else None, "the start of the take")
            time.sleep(.5)
            (folder / "resize.flag").touch()
            index = rr.await_value(session.process, lambda: json.loads(path.read_bytes()), "the index after the resize", 40)
            session.shot += 1
            check(index["status"] == "operation_swapchain_destroyed", index["status"])
            rows = index["frames"]
        else:
            _, index, _ = session.request(mode, f":generic-manual60:{n}:{keys}{suffix}", seconds=40)
            rows = rr.complete_take(session, index, n)
        if pause:
            check(f"pause:{pause[0]},{pause[1]}" in index.get("testFaults", ""), index.get("testFaults"))
        check({rr.digest_layers(folder / r["file"]) for r in rows} <= known, "main layers differ from the quiet take")
        out = {"frames": len(rows), "status": index["status"]}
        if not suffix:
            return out
        out.update(windows(folder, rows, before, after))
        if mode == 9:
            # The clears asked during the take's paused Presents: either the host lets them
            # wait for Present (ReShade holds the context there) or they land in the gap.
            waits = [int(v) for v in (folder / "clears.txt").read_text().split()]
            out["clearsHeldByPresent"] = sum(v >= pause[1] // 2 for v in waits)
            refused = out["reference"].get("incomparable:reference_" + DURING, 0)
            check(out["clearsHeldByPresent"] + refused >= n * 3 // 4, f"the clears missed the gap: {out}")
        allowed = ("captured", "incomparable:reference_" + CROSS, "incomparable:reference_" + DURING,
                   "incomparable:stage_" + CROSS, "incomparable:stage_" + DURING)
        for counts in (out["reference"], out["stage"]):
            check(all(k in allowed or k.startswith("skipped:") for k in counts), counts)
        if mode == 11:
            _, later, _ = session.request(0, f":generic-manual60:24:{keys}:ref-stage", seconds=40)
            rows = rr.complete_take(session, later, 24)
            out["nextTake"] = windows(folder, rows, before, after)
            check(out["nextTake"]["reference"] == {"captured": 24}, out["nextTake"])
        return out


def main():
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("output", type=Path)
    parser.add_argument("--reshade", required=True, type=Path)
    parser.add_argument("--addon", required=True, type=Path)
    parser.add_argument("--expect-failures", action="store_true")
    args = parser.parse_args()
    compiler = shutil.which("cl.exe")
    check(compiler is not None, "Run from an x64 Native Tools Command Prompt")
    args.output = args.output.resolve()
    (args.output / "build").mkdir(parents=True, exist_ok=False)
    exe = args.output / "build" / "fixture.exe"
    subprocess.run([compiler, "/nologo", "/std:c++17", "/EHsc", "/O2", "/W4", "/utf-8", str(rr.HERE / "fixture.cpp"),
                    "/link", "d3d11.lib", "dxgi.lib", "user32.lib", "d3dcompiler.lib", "/out:" + str(exe)],
                   cwd=exe.parent, check=True, stdout=subprocess.DEVNULL)
    results = {"schema": "reference-threads-hardware-fixture-v1", "addonSha256": rr.digest(args.addon)}
    failed = []
    for name, mode, pause, n in (("control", 10, None, 48),
                                 ("gap", 9, (1, 40), 24),
                                 ("hammer", 10, None, 120),
                                 ("hammer-between", 10, (2, 2), 48),
                                 ("hammer-holding", 10, (3, 2), 48),
                                 ("hammer-selected", 10, (4, 2), 48),
                                 ("resize", 11, None, 0),
                                 ("resize-holding", 11, (3, 2), 0),
                                 ("fresh", 12, None, 48)):
        try:
            results[name] = scenario(args, exe, name, mode, pause, n, "" if name == "control" else ":ref-stage")
        except (RuntimeError, TimeoutError, subprocess.TimeoutExpired) as error:
            results[name] = {"failed": f"{type(error).__name__}: {error}"[:600]}
            failed.append(name)
        print(name, json.dumps(results[name], ensure_ascii=False), flush=True)
    (args.output / "results.json").write_text(json.dumps(results, indent=1, ensure_ascii=False) + "\n", encoding="utf-8")
    check(args.expect_failures or not failed, "failed: " + ", ".join(failed))


if __name__ == "__main__":
    sys.exit(main())
