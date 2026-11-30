"""Check a packaged stencil reviewer with genuine GPU reports and rehashed negative controls."""
import argparse
from copy import deepcopy
from hashlib import file_digest
import json
from pathlib import Path
import shutil
import struct
import subprocess
from tempfile import TemporaryDirectory


def digest(path):
    with path.open("rb") as stream:
        return file_digest(stream, "sha256").hexdigest()


def invoke(tool, command, report, output, expect):
    run = subprocess.run([tool, command, report, "-o", output], capture_output=True, timeout=120)
    if not expect:
        assert run.returncode != 0 and not output.exists(), (run.stdout, run.stderr, output)
        return run.stderr.decode("utf8").strip()
    assert run.returncode == 0, run.stderr
    answer = json.loads(run.stdout)
    target = output / "receipt.json"
    assert list(output.iterdir()) == [target]
    proof = json.loads(target.read_bytes())
    src = proof["source"]
    assert answer["receiptSha256"] == digest(target) and answer["sourceSha256"] == src["reportSha256"] == digest(report)
    assert answer["status"] == proof["status"] == "conditional_on_frozen_stencil_inputs"
    assert proof["schema"] == "conditional-frozen-stencil-review-v1" and proof["resetDraws"] == 2
    assert proof["sceneIndependence"] == "unverified" and proof["mergeable"] is False and proof["sceneChangeTested"] is False
    assert proof["changedDepth"] == 0 and proof["changedStencil"] == sum(proof["newStencilValues"].values())
    for kind, prop, size in (("after", "replayOriginalSha256", "nativeAfterComparedBytes"),
                             ("postDepthStencil", "replayPostDepthStencilSha256", "nativeDepthStencilComparedBytes")):
        path = report.parent / src["files"][kind]
        assert digest(path) == proof[prop] == src["sha256"][kind] and path.stat().st_size == proof[size]
    return dict(**answer, changedRgb=proof["changedRgb"], changedStencil=proof["changedStencil"],
                comparedD24S8Bytes=proof["nativeDepthStencilComparedBytes"], comparedRGBABytes=proof["nativeAfterComparedBytes"])


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("reviewer", type=Path)
    parser.add_argument("rgb_neutral", type=Path, help="Native masked REPLACE fixture with zero changed RGB and a changed stencil")
    parser.add_argument("--positive", type=Path, action="append", default=[])
    parser.add_argument("--unsupported", type=Path, action="append", default=[])
    args = parser.parse_args()
    tool = args.reviewer.resolve(strict=True)
    original = args.rgb_neutral.resolve(strict=True)
    base = json.loads(original.read_bytes())
    ordinal = base["drawPair"]["directDrawOrdinalCaptured"]
    def cap(obj):
        return obj["events"][ordinal - 1]["pixelCapture"]
    def pkt(obj):
        return cap(obj)["conditionalPacket"]
    p = pkt(base)
    cases = {"accepted": {}, "rejected": {}}
    with TemporaryDirectory() as sandbox:
        root = Path(sandbox)
        output = root / "refused"
        for i, source in enumerate([original, *args.positive]):
            cases["accepted"][source.name] = invoke(tool, "stencil-review", source.resolve(), root / f"ok-{i}", True)
        neutral = cases["accepted"][original.name]
        assert neutral["changedRgb"] == 0 and neutral["changedStencil"] > 0
        for source in args.unsupported:
            cases["rejected"][source.name] = invoke(tool, "stencil-review", source.resolve(), output, False)
        cases["rejected"]["read_only_command_on_writing_draw"] = invoke(tool, "conditional-review", original, output, False)
        for name in (p["file"], p["postDepthStencilFile"], cap(base)["beforeFile"], cap(base)["afterFile"]):
            shutil.copyfile(original.parent / name, root / name)
        report = root / original.name
        def reject(name, change):
            obj = deepcopy(base)
            change(obj)
            report.write_text(json.dumps(obj), encoding="utf8")
            cases["rejected"][name] = invoke(tool, "stencil-review", report, output, False)
        for name, change in [
            ("missing_request", lambda d: d["drawPair"].pop("stencilDiagnosticRequested")),
            ("wrong_selected_ordinal", lambda d: d["drawPair"].update(directDrawOrdinalCaptured=ordinal+1)),
            ("false_merge_claim", lambda d: pkt(d).update(mergeable=True)),
            ("state_unidentified", lambda d: pkt(d).update(stencilStateId=0)),
            ("wrong_report_reference", lambda d: pkt(d)["stencilState"].update(reference=0)),
            ("wrong_report_ops", lambda d: pkt(d)["stencilState"]["front"].update(passOp=999)),
            ("missing_budget_plan", lambda d: pkt(d)["stencilPreflight"].update(complete=False)),
            ("missing_copies", lambda d: pkt(d)["stencilPreflight"].update(inputCopiesQueued=0)),
            ("plan_over_budget", lambda d: pkt(d)["stencilPreflight"].update(plannedStagingBytes=48*1024**2)),
            ("wrong_post_filename", lambda d: pkt(d).update(postDepthStencilFile="../wrong.d24s8")),
            ("wrong_post_sha", lambda d: pkt(d).update(postDepthStencilSha256="0"*64)),
        ]:
            reject(name, change)
        packet = root / p["file"]
        post = root / p["postDepthStencilFile"]
        size = post.stat().st_size
        raw = packet.read_bytes()
        old_ref, = struct.unpack_from("<I", raw, 524)
        assert old_ref == p["stencilState"]["reference"]
        new_ref = old_ref ^ 0x10
        with packet.open("r+b") as f:
            f.seek(524)
            f.write(struct.pack("<I", new_ref))
        def forged_ref(obj):
            pkt(obj)["stencilState"]["reference"] = new_ref
            pkt(obj)["sha256"] = digest(packet)
        reject("rehashed_wrong_reference_unchanged_rgba", forged_ref)
        assert "replayed_post_d24s8_mismatch" in cases["rejected"]["rehashed_wrong_reference_unchanged_rgba"]
        packet.write_bytes(raw)
        def rehash_post(obj):
            pkt(obj)["postDepthStencilSha256"] = digest(post)
        post.write_bytes(raw[-size:])
        reject("rehashed_prefilled_pre_instead_of_post", rehash_post)
        assert "replayed_post_d24s8_mismatch" in cases["rejected"]["rehashed_prefilled_pre_instead_of_post"]
        shutil.copyfile(original.parent / post.name, post)
        with post.open("r+b") as f:
            f.seek(-1, 2)
            last = f.read(1)[0]
            f.seek(-1, 2)
            f.write(bytes([last ^ 1]))
        reject("rehashed_full_surface_last_byte", rehash_post)
        assert "replayed_post_d24s8_mismatch" in cases["rejected"]["rehashed_full_surface_last_byte"]
        with post.open("r+b") as f:
            f.truncate(size - 4)
        reject("rehashed_missing_last_pixel", rehash_post)
        existing = root / "ok-0"
        old = digest(existing / "receipt.json")
        rerun = subprocess.run([tool, "stencil-review", original, "-o", existing], capture_output=True, timeout=120)
        assert rerun.returncode != 0 and digest(existing/"receipt.json") == old
        cases["existingReceiptPreserved"] = True
    print(json.dumps(cases, indent=2, ensure_ascii=True))


if __name__ == "__main__":
    main()
