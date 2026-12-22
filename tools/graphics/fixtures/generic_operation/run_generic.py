"""Hardware fixture for the 0.5.0-dev generic affine operation path.

Builds fixture.exe, runs it under ReShade with the draw probe add-on, selects
the crack and smoke draws by session generic keys, records a manual 40-frame
generic sequence, decodes every frame's multiply/add layers and compares
ground_B * multiply + add with an independent GPU render of the target draws
on ground B. A MIN-blend crack must be refused. Standard library only.
"""
import argparse
from contextlib import contextmanager
import hashlib
import json
import math
import os
from pathlib import Path
import re
import shutil
import struct
import subprocess
import time

HERE = Path(__file__).resolve().parent
WIDTH, HEIGHT, EDGE = 320, 180, 16
MAX_KEYS = 128
TOLERANCE = 0.002


def check(ok, message):
    if not ok:
        raise RuntimeError(str(message))


def digest(path):
    return hashlib.sha256(Path(path).read_bytes()).hexdigest()


def write_signal(path, text):
    pending = path.with_name(path.name + ".pending")
    pending.write_text(text, encoding="ascii")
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

    def request(self, mode, suffix, seconds=20):
        self.mode(mode)
        path, marker = self.ready()
        write_signal(Path(str(path) + ".arm"), marker["token"] + suffix)
        report = await_value(self.process, lambda: json.loads(path.read_bytes()), "the native report " + suffix, seconds)
        self.shot += 1
        return path, report, marker


@contextmanager
def launch(folder, executable, args):
    folder.mkdir()
    for name in ("shaders", "cache", "temp"):
        (folder / name).mkdir()
    for source, dest in ((executable, "ffxiv_dx11.exe"), (HERE / "fixture.hlsl", "fixture.hlsl"),
                         (args.reshade, "dxgi.dll"), (args.addon, "FFxivGreenScreenDrawProbe.addon64")):
        shutil.copyfile(source, folder / dest)
    (folder / "ReShade.ini").write_text("[GENERAL]\nEffectSearchPaths=.\\shaders\nTextureSearchPaths=.\\shaders\n" +
        f"IntermediateCachePath={folder / 'cache'}\n" + "SkipLoadingDisabledEffects=1\n[OVERLAY]\nTutorialProgress=4\n",
        encoding="utf-8")
    (folder / "GreenScreenDrawProbe.lab.ini").write_text(
        f"[Capture]\nReportDirectory={folder}\nFanCast=1\nDrawPacket=0\n", encoding="utf-8")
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
    data = Path(path).read_bytes()
    check(len(data) == WIDTH * HEIGHT * 8, f"Unexpected plane size {path}")
    return [p[:3] for p in struct.iter_unpack("<4e", data)]


def decode_frame(path):
    """Return (add, multiply) as flat lists of RGB tuples, plus tile count."""
    data = Path(path).read_bytes()
    check(data[:8] == b"FANOP002", "Unexpected frame magic")
    w, h, edge, tiles, index, present = struct.unpack_from("<6I", data, 8)
    check((w, h, edge) == (WIDTH, HEIGHT, EDGE), "Unexpected frame geometry")
    check(len(data) == 32 + tiles * (4 + EDGE * EDGE * 16), "Truncated frame")
    add = [(0.0, 0.0, 0.0)] * (w * h)
    mul = [(1.0, 1.0, 1.0)] * (w * h)
    tiles_x = (w + EDGE - 1) // EDGE
    offset = 32
    for _ in range(tiles):
        (tile,) = struct.unpack_from("<I", data, offset)
        offset += 4
        tx, ty = tile % tiles_x, tile // tiles_x
        for lane in range(EDGE * EDGE):
            er, eg, eb, cx, cy, cz, cw, flags = struct.unpack_from("<8e", data, offset)
            offset += 16
            x, y = tx * EDGE + lane % EDGE, ty * EDGE + lane // EDGE
            if x >= w or y >= h:
                continue
            bits = int(flags)
            control = [1 - c if bits & (1 << i) else c for i, c in enumerate((cx, cy, cz, cw))]
            add[y * w + x] = (er, eg, eb)
            mul[y * w + x] = tuple(control[1:])
    return add, mul, tiles, index, present


def compare(add, mul, ground, reference):
    worst = 0.0
    changed = 0
    for a, m, g, r in zip(add, mul, ground, reference):
        changed += any(abs(gc - rc) > 1e-6 for gc, rc in zip(g, r))
        for c in range(3):
            value = g[c] * m[c] + a[c]
            check(math.isfinite(value), "Non-finite composite")
            worst = max(worst, abs(value - r[c]))
    return worst, changed


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("output", type=Path, help="new local result directory")
    parser.add_argument("--reshade", required=True, type=Path, help="64-bit ReShade DXGI DLL with add-on support")
    parser.add_argument("--addon", required=True, type=Path, help="built FFxivGreenScreenDrawProbe.addon64")
    parser.add_argument("--frames", type=int, default=40)
    args = parser.parse_args()
    for key in ("reshade", "addon"):
        setattr(args, key, getattr(args, key).resolve(strict=True))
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
    results = {"schema": "generic-operation-hardware-fixture-v1", "addonSha256": digest(args.addon),
               "reshadeSha256": digest(args.reshade)}
    with launch(output / "session", exe, args) as session:
        folder = session.folder
        _, marker = session.ready()
        check(marker.get("genericOperationSupported") is True and marker.get("genericOperationMaxKeys") == MAX_KEYS, marker)

        # 1. Identity report: generic keys for the crack (ordinal 2) and smoke (ordinal 4).
        _, identity, _ = session.request(0, ":draw-identity")
        rows = {row["drawOrdinal"]: row for row in identity["events"] if "drawOrdinal" in row}
        check(all(rows.get(n, {}).get("genericDrawKey") for n in (1, 2, 3, 4)), "Missing generic keys")
        crack, spark, smoke = rows[2]["genericDrawKey"], rows[3]["genericDrawKey"], rows[4]["genericDrawKey"]
        check(len({crack, spark, smoke}) == 3, "Generic keys collide")
        results["identity"] = {"crack": crack, "spark": spark, "smoke": smoke,
                               "smokeElementCount": rows[4].get("elementCount")}

        # 2. Rejected requests stay unaccepted (no report, process alive).
        path, marker2 = session.ready()
        fillers = [f"{n:016x}" for n in range(1, MAX_KEYS)]   # keys nothing is drawn with
        for bad in (f":generic-manual60:1:{crack}", f":generic-manual60:40:{crack},{crack}",
                    ":generic-manual60:40:ABCDEF0123456789", ":generic-manual60:40:",
                    f":generic-manual60:40:{crack},{smoke}," + ",".join(fillers)):   # one too many
            write_signal(Path(str(path) + ".arm"), marker2["token"] + bad)
            time.sleep(.3)
            check(not path.exists() and session.process.poll() is None, "Unexpected acceptance: " + bad)

        # 3. Generic recording of crack + smoke, the spark is interleaved but not selected.
        # The request is as long as it can be, with the two real keys at its ends.
        asked = [crack, *fillers[:MAX_KEYS - 2], smoke]
        started = time.monotonic()
        index_path, index, _ = session.request(0, f":generic-manual60:{args.frames}:" + ",".join(asked), seconds=60)
        results["recordSeconds"] = round(time.monotonic() - started, 3)
        check(index.get("schema") == "generic-native-operation-sequence-v1", index.get("schema"))
        check(index.get("status") == "complete", index.get("status"))
        check(index.get("genericKeys") == asked, index.get("genericKeys"))
        frames = index["frames"]
        check(len(frames) == args.frames, f"Expected {args.frames} frames, got {len(frames)}")
        ground = read_plane(folder / "holdout-ground.rgba16f")
        references = {n: read_plane(folder / f"holdout-{n}.rgba16f") for n in (3, 6)}
        per_frame = []
        for frame in frames:
            check(frame.get("genericDraws") == 2, f"Frame {frame['index']} selected {frame.get('genericDraws')} draws")
            check(frame.get("affineMismatch") is False, f"Frame {frame['index']} failed the gray-plate check")
            add, mul, tiles, _, _ = decode_frame(folder / frame["file"])
            errors = {n: compare(add, mul, ground, ref)[0] for n, ref in references.items()}
            best = min(errors, key=errors.get)
            per_frame.append({"index": frame["index"], "tiles": tiles, "smokeVertices": best,
                              "maxAbsLinearRgbError": errors[best], "otherVariantError": errors[6 if best == 3 else 3]})
        _, changed = compare(*decode_frame(folder / frames[0]["file"])[:2], ground, read_plane(folder / "holdout-3.rgba16f"))
        worst = max(f["maxAbsLinearRgbError"] for f in per_frame)
        variants = {f["smokeVertices"] for f in per_frame}
        results["sequence"] = {"frames": len(per_frame), "maxAbsLinearRgbError": worst, "smokeVariantsSeen": sorted(variants),
                               "minOtherVariantError": min(f["otherVariantError"] for f in per_frame),
                               "perFrame": per_frame}
        check(worst < TOLERANCE, f"Held-out composite error {worst}")
        check(variants == {3, 6}, "Varying smoke vertex counts were not both captured under one key")

        # 4. MIN-blend crack: identity gives a new key; the generic session must refuse it.
        _, identity_min, _ = session.request(1, ":draw-identity")
        rows_min = {row["drawOrdinal"]: row for row in identity_min["events"] if "drawOrdinal" in row}
        crack_min = rows_min[2]["genericDrawKey"]
        check(crack_min != crack, "MIN crack reused the alpha-over key")
        _, refused, _ = session.request(1, f":generic-manual60:{args.frames}:{crack_min}", seconds=60)
        results["minBlend"] = {"status": refused.get("status"), "frames": len(refused.get("frames", []))}
        check(refused.get("status") == "generic_unsupported_min_max_blend", refused.get("status"))
    results["adapter"] = (output / "session" / "stdout.txt").read_text(errors="replace").strip()
    (output / "results.json").write_text(json.dumps(results, indent=2) + "\n", encoding="utf-8")
    print(json.dumps({k: v for k, v in results.items() if k != "sequence"} |
                     {"sequence": {k: v for k, v in results["sequence"].items() if k != "perFrame"}}, indent=1))


if __name__ == "__main__":
    main()
