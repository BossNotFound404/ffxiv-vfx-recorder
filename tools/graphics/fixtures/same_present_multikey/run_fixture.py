"""Exercise real D3D11 same-Present capture and private replay in an isolated fixture process."""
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
WIDTH, HEIGHT = 320, 180


def check(ok, message):
    if not ok:
        raise RuntimeError(str(message))


def digest(path):
    return hashlib.sha256(path.read_bytes()).hexdigest()


def write_signal(path, text):
    pending = path.with_name(path.name + ".pending")
    pending.write_text(text, encoding="ascii")
    pending.replace(path)


def await_value(process, read, description, seconds=12):
    deadline = time.monotonic() + seconds
    while time.monotonic() < deadline:
        check(process.poll() is None, "Test window closed before " + description)
        try:
            result = read()
            if result is not None:
                return result
        except (FileNotFoundError, PermissionError, json.JSONDecodeError):
            pass
        time.sleep(.015)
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
                    check(item.get("processId") == self.process.pid and re.fullmatch("[0-9a-f]{32}", item.get("token", "")),
                          "Unexpected request owner")
                    return marker.with_name(marker.name.removesuffix(".ready.json")), item
        return await_value(self.process, find, "a new native ready marker")

    def request(self, mode, suffix):
        self.mode(mode)
        path, marker = self.ready()
        write_signal(Path(str(path) + ".arm"), marker["token"] + suffix)
        frame = await_value(self.process, lambda: json.loads(path.read_bytes()), "the native capture report")
        check(frame.get("processId") == self.process.pid and frame.get("sessionShot") == self.shot, "Wrong report owner")
        self.shot += 1
        return path, frame

    def rejected(self, suffix):
        path, marker = self.ready()
        write_signal(Path(str(path) + ".arm"), marker["token"] + suffix)
        time.sleep(.25)
        check(not path.exists() and self.process.poll() is None, "Unexpected acceptance: " + suffix)

    def keys(self, mode):
        _, frame = self.request(mode, ":draw-identity")
        return list(dict.fromkeys(row["multiDrawKey"] for row in frame["events"] if row.get("multiDrawKey")))

    def group(self, mode, keys, expected, index, packets=True):
        suffix = (":draw-keys-packet:" if packets else ":draw-keys:") + ",".join(keys)
        path, frame = self.request(mode, suffix)
        group = frame["drawMulti"]
        check(frame["pixelCaptureMode"] == "draw_multi_key_rt0" and group["requestedKeys"] == keys and
              group["status"] == expected and group["packetRequested"] is packets and group["transferVerified"] is False, group)
        matching = [row for row in frame["events"] if row.get("multiDrawKey") in keys]
        actual = [row for row in frame["events"] if "pixelCapture" in row]
        check(group["matchCount"] == len(matching) and actual == matching[:4] and
              group["selectedOrdinals"] == [row["drawOrdinal"] for row in actual], "Wrong retained draws")
        for row in actual:
            capture = row["pixelCapture"]
            check(capture["forwarded"] and capture["layout"] == "rgba16f", capture)
            for field in ("before", "after"):
                check(digest(self.folder / capture[field + "File"]) == capture[field + "Sha256"], "Wrong plane digest")
            if not packets:
                check("drawPacket" not in capture, "Plain request emitted a packet")
        index.append(dict(session=self.folder.name, report=path.name, mode=mode, status=expected))
        return actual


@contextmanager
def launch(folder, executable, args, packets):
    folder.mkdir()
    for name in ("shaders", "cache", "temp"):
        (folder / name).mkdir()
    for source, dest in ((executable, "ffxiv_dx11.exe"), (HERE / "fixture.hlsl", "fixture.hlsl"),
                         (args.reshade, "dxgi.dll"), (args.addon, "FFxivGreenScreenDrawProbe.addon64")):
        shutil.copyfile(source, folder / dest)
    (folder / "ReShade.ini").write_text("[GENERAL]\nEffectSearchPaths=.\\shaders\nTextureSearchPaths=.\\shaders\n" +
        f"IntermediateCachePath={folder / 'cache'}\n" + "SkipLoadingDisabledEffects=1\n[OVERLAY]\nTutorialProgress=4\n", encoding="utf-8")
    (folder / "GreenScreenDrawProbe.lab.ini").write_text(
        f"[Capture]\nReportDirectory={folder}\nDrawPacket={int(packets)}\n", encoding="utf-8")
    env = os.environ.copy()
    env.pop("GREEN_SCREEN_DRAW_REPORT", None)
    env["TMP"] = env["TEMP"] = str(folder / "temp")
    with (folder / "stdout.txt").open("w") as out, (folder / "stderr.txt").open("w") as err:
        proc = subprocess.Popen([str(folder / "ffxiv_dx11.exe")], cwd=folder, env=env, stdout=out, stderr=err,
                                creationflags=subprocess.CREATE_NO_WINDOW)
        try:
            yield Session(folder, proc), env
        finally:
            (folder / "stop.flag").touch()
            try:
                proc.wait(timeout=5)
            except subprocess.TimeoutExpired:
                proc.terminate()
                proc.wait(timeout=5)
    check(proc.returncode == 0, (folder / "stderr.txt").read_text(errors="replace"))


def heldout(session, reference, alternate, replay, env):
    folder = session.folder
    markers = ("before", "crack", "spark", "after")
    for i, (original, changed) in enumerate(zip(reference, alternate)):
        check(original["identity"] == changed["identity"], "Frozen draw identities differ")
        first, other = original["pixelCapture"], changed["pixelCapture"]
        check(min(first["rgbByteChangedPixels"], other["rgbByteChangedPixels"]) > 0, "A positive target did not affect RGB")
        for mode, captured in ((16, first), (17, other)):
            for field, marker in (("before", markers[i]), ("after", markers[i+1])):
                check(digest(folder / captured[field+"File"]) == digest(folder / f"direct-{mode}.{marker}.rgba16f"),
                      "Captured plane differs from direct GPU render")
        packet = first["drawPacket"]
        artifact = folder / packet["file"]
        check(packet["status"] == "captured" and digest(artifact) == packet["sha256"] and
              packet["beforeSha256"] == first["beforeSha256"] and packet["afterSha256"] == first["afterSha256"],
              "Private packet has incorrect provenance")
        destination = folder / f"replay-{i+1}"
        subprocess.run([replay, "--rgb-controls", artifact, folder/first["beforeFile"], folder/first["afterFile"],
                        destination, folder/other["beforeFile"]], cwd=folder, env=env, check=True, timeout=45,
                       stdout=subprocess.DEVNULL)
        check(digest(destination / "terrain.rgba16f") == digest(folder / other["afterFile"]),
              "Private replay differs from independently rendered altered ground")

    def plane(mode, marker):
        data = (folder / f"direct-{mode}.{marker}.rgba16f").read_bytes()
        check(len(data) == WIDTH * HEIGHT * 8, "Unexpected FP16 plane size")
        return struct.iter_unpack("<4e", data)

    error = 0.0
    changes = 0
    for before, crack, spark, smoke, background, final in zip(*(plane(16, m) for m in markers), plane(17, "before"), plane(17, "after")):
        check(all(math.isfinite(value) for pixel in (before, crack, spark, smoke, background, final) for value in pixel),
              "Non-finite pixel in controlled scene")
        check(before[3] > 0 and spark[3] < 1, "Underdetermined alpha in controlled scene")
        changes += before[:3] != background[:3]
        factor_crack = crack[3] / before[3]
        factor_smoke = (1-smoke[3]) / (1-spark[3])
        for c in range(3):
            after_crack = crack[c] + factor_crack * (background[c] - before[c])
            after_spark = after_crack + spark[c] - crack[c]
            error = max(error, abs(smoke[c] + factor_smoke * (after_spark - spark[c]) - final[c]))
    check(changes == WIDTH*HEIGHT and error < .002, "Joint transfer did not reproduce the independent second ground")
    return {"changedGroundPixels": changes, "maximumAbsoluteLinearRgbError": error, "allThreePrivateRendersByteExact": True}


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("output", type=Path, help="new local result directory")
    parser.add_argument("--reshade", required=True, type=Path, help="official 64-bit ReShade DXGI DLL with add-on support")
    parser.add_argument("--addon", required=True, type=Path, help="built FFxivGreenScreenDrawProbe.addon64")
    parser.add_argument("--replay", required=True, type=Path, help="built replay_draw_packet.exe")
    args = parser.parse_args()
    check(os.name == "nt", "The fixture requires Windows x64 and D3D11 feature level 11.1 hardware")
    for key in ("reshade", "addon", "replay"):
        setattr(args, key, getattr(args, key).resolve(strict=True))
    compiler = shutil.which("cl.exe")
    check(compiler is not None, "Run from an x64 Native Tools Command Prompt with the Windows SDK")
    if "VSCMD_ARG_TGT_ARCH" in os.environ:
        check(os.environ["VSCMD_ARG_TGT_ARCH"].lower() in ("x64", "amd64"), "Use the x64 C++ developer prompt")
    output = args.output.resolve()
    output.mkdir(parents=True, exist_ok=False)
    build = output / "build"
    build.mkdir()
    exe = build / "fixture.exe"
    subprocess.run([compiler, "/nologo", "/std:c++17", "/EHsc", "/O2", "/W4", "/utf-8", str(HERE/"fixture.cpp"),
                    "/link", "d3d11.lib", "dxgi.lib", "user32.lib", "d3dcompiler.lib", "/out:"+str(exe)], cwd=build, check=True)
    tests = []
    with launch(output/"packet-enabled", exe, args, True) as (session, env):
        _, marker = session.ready()
        check(marker["drawMultiKeySupported"] and marker["drawPairPacketSupported"] and
              (marker["drawMultiKeyMaxKeys"], marker["drawMultiKeyMaxPairs"]) == (3, 4), marker)
        keys = session.keys(16)
        check(len(keys) == 3, "Expected three distinct draw families")
        for malformed in (keys[:1], [keys[0], keys[0]], keys+["0123456789abcdef"], [keys[0], "ABCDEF1234567890"]):
            session.rejected(":draw-keys:" + ",".join(malformed))
        ref = session.group(16, keys, "contiguous_evidence", tests)
        alt = session.group(17, list(reversed(keys)), "contiguous_evidence", tests, False)
        metrics = heldout(session, ref, alt, args.replay, env)
        for mode, status in ((18, "intervening_direct_draw"), (19, "intervening_resource_command"),
                             (20, "match_budget_exceeded"), (23, "contiguous_evidence")):
            rows = session.group(mode, keys, status, tests)
            if mode == 19:
                check(rows[0]["pixelCapture"]["afterSha256"] == rows[1]["pixelCapture"]["beforeSha256"],
                      "The invisible round-trip copy control did not preserve bytes")
        for mode, status in ((21, "rt0_mismatch"), (22, "private_packet_unavailable"), (24, "private_packet_unavailable")):
            rows = session.group(mode, session.keys(mode), status, tests)
            if mode in (22, 24):
                reason = "mutable_or_scene_texture_input" if mode == 22 else "packet_staging_budget"
                check(any(row["pixelCapture"]["drawPacket"]["status"] == reason for row in rows), reason)
        for suffix in (":draw-pair:2", ":draw-key:"+keys[0]):
            path, old = session.request(0, suffix)
            check("drawMulti" not in old and old["drawPair"]["directDrawOrdinalCaptured"] == 2, "Legacy pair selection failed")
            tests.append(dict(session=session.folder.name, report=path.name, status=old["drawPair"]["status"]))
    with launch(output/"packet-disabled", exe, args, False) as (session, _):
        _, marker = session.ready()
        check(not marker.get("drawPairPacketSupported"), "Unexpected packet capability")
        new_keys = session.keys(16)
        check(len(new_keys) == 3 and set(keys).isdisjoint(new_keys), "Session salt missing")
        session.rejected(":draw-keys-packet:"+",".join(new_keys))
        session.group(16, keys, "requested_key_absent", tests, False)
        session.group(16, new_keys[:2], "contiguous_evidence", tests, False)
    summary = {"schema":"same-present-multikey-hardware-fixture-v1", "addonSha256":digest(args.addon),
               "replaySha256":digest(args.replay), "reshadeSha256":digest(args.reshade),
               "adapter":(output/"packet-enabled"/"stdout.txt").read_text(errors="replace").strip(),
               "heldOut":metrics, "checks":tests}
    (output/"results.json").write_text(json.dumps(summary, indent=2)+"\n", encoding="utf-8")
    print(json.dumps(metrics))


if __name__ == "__main__":
    main()
