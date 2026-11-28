"""Exercise the packaged checker against a genuine keyed capture and optional native controls."""
import argparse
from copy import deepcopy
from hashlib import file_digest, sha256
import json
from pathlib import Path
import shutil
import subprocess
from tempfile import TemporaryDirectory


def digest(path):
    with path.open("rb") as stream:
        return file_digest(stream, "sha256").hexdigest()


def run(exe, source, output, expected):
    result = subprocess.run([exe, "conditional-review", source, "-o", output], capture_output=True, timeout=120)
    if expected:
        assert result.returncode == 0, result.stderr
        status = json.loads(result.stdout)
        receipt = output / "receipt.json"
        assert list(output.iterdir()) == [receipt] and digest(receipt) == status["receiptSha256"]
        data = json.loads(receipt.read_bytes())
        assert status["sourceSha256"] == data["source"]["reportSha256"] == digest(source)
        assert data["schema"] == "conditional-frozen-original-review-v1"
        assert data["status"] == status["status"] == "conditional_on_frozen_inputs"
        assert data["sceneIndependence"] == "unverified" and data["sceneChangeTested"] is False
        assert data["replayOriginalSha256"] == data["source"]["sha256"]["after"]
        assert data["nativeAfterComparedBytes"] == 8 * data["source"]["crop"]["width"] * data["source"]["crop"]["height"]
        return status
    assert result.returncode != 0 and not output.exists(), (result.stdout, result.stderr, output)
    return result.stderr.decode("utf8").strip()


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("reviewer", type=Path)
    parser.add_argument("keyed", type=Path, help="Key-selected, complete native frozen-input report")
    parser.add_argument("--positive", type=Path, action="append", default=[])
    parser.add_argument("--unsupported", type=Path, action="append", default=[])
    args = parser.parse_args()
    exe = args.reviewer.resolve(strict=True)
    doc = json.loads(args.keyed.read_bytes())
    ordinal = doc["drawPair"]["directDrawOrdinalCaptured"]
    assert doc["drawPair"].get("requestedKey")
    original = lambda d: d["events"][ordinal - 1]["pixelCapture"]
    packet = lambda d: original(d)["conditionalPacket"]
    inventory = lambda d: packet(d)["inventory"]
    results = {"accepted": {}, "rejected": {}}
    with TemporaryDirectory() as scratch:
        root = Path(scratch)
        output = root / "rejected"
        for i, path in enumerate([args.keyed, *args.positive]):
            results["accepted"][path.name] = run(exe, path.resolve(), root / f"ok-{i}", True)
        for path in args.unsupported:
            results["rejected"][path.name] = run(exe, path.resolve(), output, False)
        report = root / args.keyed.name
        cap = original(doc)
        for name in (cap["beforeFile"], cap["afterFile"], packet(doc)["file"]):
            shutil.copyfile(args.keyed.parent / name, root / name)
        def changed(label, mutate):
            record = deepcopy(doc)
            mutate(record)
            report.write_text(json.dumps(record), encoding="utf8")
            results["rejected"][label] = run(exe, report, output, False)
        for label, mutate in [
            ("strict_protocol_alias", lambda d: original(d).update(drawPacket={})),
            ("key_first_match", lambda d: d["drawPair"].update(keyMatchCount=77)),
            ("wrong_selected", lambda d: d["drawPair"].update(directDrawOrdinalCaptured=ordinal+1)),
            ("target_id", lambda d: original(d).update(identityResourceId=54321)),
            ("packet_filename", lambda d: packet(d).update(file="../sample.packet")),
            ("packet_sha", lambda d: packet(d).update(sha256="0"*64)),
            ("before_sha", lambda d: packet(d).update(beforeSha256="0"*64)),
            ("partial_inventory", lambda d: inventory(d).update(textureAndDepthBytesComplete=False)),
            ("wrong_shader", lambda d: inventory(d).update(vsId=12345)),
            ("wrong_texture_shape", lambda d: inventory(d)["textures"][0].update(width=8191)),
            ("missing_depth_inventory", lambda d: inventory(d)["depthStencil"].update(inspected=False)),
            ("unconfirmed_depth_writes", lambda d: original(d)["pipelineConstraints"]["depthStencil"].update(depthMayWrite=True)),
            ("native_budget", lambda d: packet(d).update(packetBudgetBytes=100000000)),
            ("crop_header", lambda d: original(d).update(x=original(d)["x"]-1)),
        ]:
            changed(label, mutate)
        binary = root / packet(doc)["file"]
        with binary.open("r+b") as stream:
            stream.seek(20)
            original_ordinal = stream.read(4)
            stream.seek(20)
            stream.write((ordinal+1).to_bytes(4, "little"))
        changed("rehashed_wrong_packet_ordinal", lambda d: packet(d).update(sha256=digest(binary)))
        with binary.open("r+b") as stream:
            stream.seek(20)
            stream.write(original_ordinal)
        after = root / cap["afterFile"]
        with after.open("r+b") as stream:
            first = stream.read(1)
            stream.seek(0)
            stream.write(bytes([first[0] ^ 1]))
        def rehash_after(record):
            packet(record)["afterSha256"] = digest(after)
            if "afterSha256" in original(record):
                original(record)["afterSha256"] = digest(after)
        changed("rehashed_wrong_after_pixel", rehash_after)
        assert "baseline_differs_from_native_after" in results["rejected"]["rehashed_wrong_after_pixel"], results
        # A prior successful output stays byte-identical if the user repeats the command.
        receipt = root/"ok-0"/"receipt.json"
        before = digest(receipt)
        attempt = subprocess.run([exe, "conditional-review", args.keyed.resolve(), "-o", receipt.parent], capture_output=True)
        assert attempt.returncode != 0 and digest(receipt) == before
        results["existingReceiptPreserved"] = True
    print(json.dumps(results, indent=2, ensure_ascii=True))


if __name__ == "__main__":
    main()
