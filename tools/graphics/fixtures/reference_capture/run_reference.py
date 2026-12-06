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
  budget    ReferenceQueueMiB=1: references are skipped with reason
            reference_queue_limit while every main frame is still written
  off       the same take without ":ref" has no reference field or file; with
            --old-addon its index keys and decoded layers equal the old add-on's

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
                    "render mode " + str(number))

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
def launch(folder, executable, reshade, addon, extra_ini=""):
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


def decode_reference(path):
    """.fanref -> (before, after, written mask, header)."""
    data = Path(path).read_bytes()
    check(data[:8] == b"FANREF01", "Unexpected reference magic")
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


def identity_keys(session):
    _, identity, _ = session.request(0, ":draw-identity", seconds=20)
    rows = {row["drawOrdinal"]: row for row in identity["events"] if "drawOrdinal" in row}
    crack, spark, smoke = rows[2]["genericDrawKey"], rows[3]["genericDrawKey"], rows[4]["genericDrawKey"]
    check(len({crack, spark, smoke}) == 3, "Generic keys collide")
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

        # off: the same take without ":ref"
        off_path, off, _ = session.request(0, f":generic-manual60:{n}:{keys}")
        check(off.get("status") == "complete", off.get("status"))
        check(not any(k.startswith("reference") for k in off), [k for k in off if k.startswith("reference")])
        check(not any(k.startswith("reference") for r in off["frames"] for k in r), "reference field in an off take")
        check(not list(folder.glob(off_path.name + ".frame-*.fanref")), "an off take wrote .fanref files")
        results["off"] = {"frames": len(off["frames"]), "indexKeys": sorted(off),
                          "frameKeys": sorted(off["frames"][0])}
        off_layers = [decode_layers(folder / r["file"]) for r in off["frames"][:4]]

    with launch(output / "budget", exe, args.reshade, args.addon, "ReferenceQueueMiB=1\n") as session:
        folder = session.folder
        crack, smoke = identity_keys(session)
        _, index, _ = session.request(0, f":generic-manual60:{n}:{crack},{smoke}:ref")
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
            old_layers = [decode_layers(folder / r["file"]) for r in old["frames"][:4]]
            same = all(any(np.array_equal(a[0], b[0]) and np.array_equal(a[1], b[1]) for b in old_layers)
                       for a in off_layers)
            check(same, "decoded layers differ from the old add-on")
            results["offVsOld"] = {"indexKeysEqual": True, "frameKeysEqual": True, "layersEqual": True,
                                   "oldAddonSha256": digest(args.old_addon)}

    results["adapter"] = (output / "session" / "stdout.txt").read_text(errors="replace").strip()
    (output / "results.json").write_text(json.dumps(results, indent=1, ensure_ascii=False) + "\n", encoding="utf-8")
    print(json.dumps(results, indent=1, ensure_ascii=False))


if __name__ == "__main__":
    main()
