"""Match authored texture fingerprints to shader resource views stored in native draw packets."""

import argparse
from hashlib import sha256
import json
import os
from pathlib import Path
import re
import struct
import sys
import tempfile

from draw_pair_selection import selected_ordinal


END = 0xffffffff
MAX_PACKET = 160 * 1024**2
MAX_JSON = 32 * 1024**2
FORMATS = {0x3420: "BC1", 0x3430: "BC2", 0x3431: "BC3", 0x1131: "A8", 0x1450: "BGRA8"}
CROP = ("targetWidth", "targetHeight", "x", "y", "width", "height")


class Unavailable(ValueError):
    """The capture is genuine but its storage cannot be used by this reader."""


def check(condition, message):
    if not condition:
        raise ValueError(message)


def disk_path(path):
    # Win32 applications may be launched without the longPathAware manifest.
    path = os.path.abspath(path)
    if os.name == "nt" and not path.startswith("\\\\?\\"):
        path = "\\\\?\\UNC\\" + path[2:] if path.startswith("\\\\") else "\\\\?\\" + path
    return Path(path)


def read_limited(path, limit):
    with path.open("rb") as stream:
        size = os.fstat(stream.fileno()).st_size
        check(0 < size <= limit, f"Invalid file size for {path.name}.")
        data = stream.read(size + 1)
        check(len(data) == size, f"File size changed while reading {path.name}.")
        return data


class Reader:
    def __init__(self, raw):
        self.data = memoryview(raw)
        self.pos = 0

    def take(self, count):
        end = self.pos + count
        check(0 <= count and end <= len(self.data), "Truncated draw packet.")
        data = self.data[self.pos:end]
        self.pos = end
        return data

    def uint(self):
        return struct.unpack("<I", self.take(4))[0]

    def skip_blob(self):
        self.take(self.uint())


def plane_size(fmt, w, h):
    if 70 <= fmt <= 84 or 97 <= fmt <= 99:
        block = 8 if 70 <= fmt <= 72 or 79 <= fmt <= 81 else 16
        return ((w + 3) // 4) * block, (h + 3) // 4
    for low, high, unit in ((1, 4, 16), (5, 8, 12), (9, 18, 8), (23, 47, 4),
                            (48, 59, 2), (60, 65, 1), (87, 87, 4), (90, 91, 4)):
        if low <= fmt <= high:
            return w * unit, h
    raise Unavailable(f"Packet texture format {fmt} has no known byte layout.")


def storage_for(fmt, view):
    for base, kind in ((70, "BC1"), (73, "BC2"), (76, "BC3")):
        if base <= fmt <= base + 2 and view in (base + 1, base + 2):
            return kind, "raw"
    if fmt == view == 65:
        return "A8", "raw"
    if fmt in (87, 90, 91) and view in (87, 91):
        return "BGRA8", "raw"
    if fmt in (27, 28, 29) and view in (28, 29):
        return "BGRA8", "RGBA8_to_BGRA8"
    return None, None


def texture(reader, version, view=None):
    w, h, levels, array, fmt, samples, quality, *_ = struct.unpack("<11I", reader.take(44))
    check(0 < w <= 8192 and 0 < h <= 8192 and 0 < levels <= 15 and array == samples == 1 and quality == 0,
          "Invalid single-sample texture descriptor.")
    storage, conversion = storage_for(fmt, view)
    mips = []
    for level in range(levels):
        width, height = max(1, w >> level), max(1, h >> level)
        pitch, rows = plane_size(fmt, width, height)
        size = pitch * rows
        if version == 2 and fmt == 44 and pitch >= 128:
            stored = reader.uint()
            check(0 < stored <= size, "Invalid compressed depth length.")
            size = stored
        raw = reader.take(size)
        if storage is None:
            continue
        if conversion == "RGBA8_to_BGRA8":
            # Lossless byte permutation into the .tex on-disk channel order.
            bgra = bytearray(raw)
            bgra[0::4], bgra[2::4] = raw[2::4], raw[0::4]
            raw = bgra
        mips.append(sha256(raw).hexdigest())
    return dict(width=w, height=h, levels=levels, resourceFormat=fmt, viewFormat=view, storage=storage,
                comparison=conversion, mipSha256=mips,
                reason=None if storage else "Unsupported resource/view format for authored texture comparison.")


def scan_packet(raw):
    if len(raw) >= 8:
        magic, version = struct.unpack_from("<4sI", raw)
        if magic != b"TDP1" or version not in (1, 2):
            raise Unavailable("Unsupported Win64 draw packet version.")
    reader = Reader(raw)
    header = reader.take(1176)
    magic, version = struct.unpack_from("<4sI", header)
    sequence, *crop, indexed = struct.unpack_from("<8I", header, 20)
    check(indexed in (0, 1), "Invalid indexed-draw flag.")
    reader.skip_blob()
    resources = []
    for stage in ("vs", "ps"):
        reader.skip_blob()
        slots = set()
        while (kind := reader.uint()) != END:
            slot = reader.uint()
            check((kind, slot) not in slots, "Duplicate shader binding.")
            slots.add((kind, slot))
            if kind == 0 and slot < 14:
                reader.skip_blob()
            elif kind == 3 and slot < 16:
                reader.take(52)
            elif kind == 2 and slot < 128:
                view, dimension, first, count, _, _ = struct.unpack("<6I", reader.take(24))
                check(dimension == 4, "Unsupported shader resource view shape.")
                resource = texture(reader, version, view)
                check(first < resource["levels"] and (count == END or 0 < count <= resource["levels"] - first),
                      "Invalid shader resource mip range.")
                resources.append(dict(stage=stage, slot=slot, firstMip=first, viewMipCount=count, **resource))
            else:
                raise Unavailable("Unsupported binary shader binding.")
    while (slot := reader.uint()) != END:
        check(slot < 32, "Invalid vertex buffer slot.")
        reader.take(8)
        reader.skip_blob()
    if indexed:
        reader.take(8)
        reader.skip_blob()
    depth = reader.uint()
    check(depth in (0, 1), "Invalid depth flag.")
    if depth:
        reader.take(24)
        texture(reader, version)
    check(reader.pos == len(raw), "Unexpected bytes after draw packet.")
    return dict(version=version, ordinal=sequence, crop=dict(zip(CROP, crop)), shaderResources=resources)


def valid_hash(value):
    return isinstance(value, str) and re.fullmatch("[0-9a-f]{64}", value) is not None


def authored_index(assets):
    index = {}
    skipped = 0
    for asset in assets:
        check(isinstance(asset["path"], str) and valid_hash(asset["sha256"]), "Invalid authored AVFX record.")
        slots = set()
        for item in asset["slots"]:
            slot = item["index"]
            check(type(slot) is int and slot >= 0 and slot not in slots, "Invalid or duplicate authored slot.")
            slots.add(slot)
            tex = item.get("texture")
            if not tex or not tex.get("mips") or tex.get("storage") not in FORMATS.values():
                skipped += 1
                continue
            w, h, storage = tex["width"], tex["height"], tex["storage"]
            check(FORMATS.get(tex["format"]) == storage and 0 < w <= 65535 and 0 < h <= 65535
                  and isinstance(item["path"], str) and 1 <= tex["levels"] == len(tex["mips"]) <= 13,
                  "Invalid authored texture geometry or storage.")
            hashes = []
            for level, mip in enumerate(tex["mips"]):
                mw, mh = max(1, w >> level), max(1, h >> level)
                if storage.startswith("BC"):
                    size = ((mw + 3) // 4) * ((mh + 3) // 4) * (8 if storage == "BC1" else 16)
                else:
                    size = mw * mh * (4 if storage == "BGRA8" else 1)
                check((mip["level"], mip["width"], mip["height"], mip["bytes"]) == (level, mw, mh, size)
                      and valid_hash(mip["sha256"]), "Invalid authored mip.")
                hashes.append(mip["sha256"])
            candidate = dict(asset=asset["path"], assetSha256=asset["sha256"], authoredSlot=slot, texture=item["path"])
            index.setdefault((storage, w, h, hashes[0]), []).append((candidate, hashes))
    return index, skipped


def selected_rows(doc, ordinal):
    events = doc.get("events")
    check(isinstance(events, list), "Native draw events missing.")
    if "drawPair" in doc:
        pair = doc["drawPair"]
        selected = selected_ordinal(doc)
        if ordinal is not None:
            check(ordinal == selected, "Explicit ordinal differs from the report's native selection.")
        if pair["status"] != "captured":
            return [], str(pair["status"])
        check(pair.get("directDrawOrdinalCaptured") == selected and all(pair.get(k) is True for k in
              ("ordinalObserved", "selectionComplete", "rt0MatchesEvent")), "Native draw selection is incomplete.")
        check(doc.get("drawIdentityStatus") == "complete" and doc.get("drawIdentityVersion") == 1
              and re.fullmatch("[0-9a-f]{32}", doc.get("drawIdentitySession", "")), "Native draw identity is incomplete.")
        check(len(events) == doc["drawCount"] + doc["drawIndexedCount"]
              and all(r["drawOrdinal"] == r["sequence"] == i for i, r in enumerate(events, 1))
              and all(doc[k] == 0 for k in ("deferredDrawsObserved", "detailRowsDropped", "drawIdentityIncompleteRows",
                                             "indirectDrawsObserved", "deferredSubmissionsObserved")),
              "Native draw selection has incomplete ordinal coverage.")
        ordinal = selected
    if ordinal is not None:
        check(type(ordinal) is int and ordinal > 0, "Invalid draw ordinal.")
        rows = [r for r in events if r["sequence"] == ordinal]
        check(len(rows) == 1, "Missing or duplicate selected draw.")
        if "drawPair" in doc:
            check(rows[0].get("drawOrdinal") == ordinal and rows[0].get("identity", {}).get("status") == "complete",
                  "Selected row and its recorded identity differ.")
            cap = rows[0].get("pixelCapture", {})
            rule = "first_matching_session_draw_key" if doc["drawPair"].get("requestedKey") else "requested_direct_draw_ordinal"
            target = [t for t in rows[0]["identity"]["renderTargets"] if t["slot"] == 0]
            check(cap.get("captureRule") == rule and len(target) == 1
                  and target[0]["viewId"] == cap.get("identityViewId") and target[0]["resourceId"] == cap.get("identityResourceId"),
                  "Recorded RT0 and selected draw identity disagree.")
        return rows, None
    rows = [r for r in events if any(k in r.get("pixelCapture", {}) for k in ("drawPacket", "alphaWitness"))]
    check(len({r["sequence"] for r in rows}) == len(rows), "Duplicate native packet ordinals.")
    return rows, None


def check_bindings(row, native, packet):
    declared = native.get("textureInputs")
    if declared is not None:
        by_slot = {(t["stage"], t["slot"]): t for t in declared}
        resources = packet["shaderResources"]
        check(len(resources) == len(by_slot) == len(declared), "Native texture binding count differs from packet.")
        for resource in resources:
            binding = by_slot.get((resource["stage"], resource["slot"]), {})
            for key, original in (("resourceFormat", "format"), ("levels", "mipLevels"), ("viewFormat", "viewFormat"),
                                  ("width", "width"), ("height", "height")):
                check(resource[key] == binding.get(original), "Native texture input differs from binary packet.")
    identity = row.get("identity", {})
    if identity.get("status") == "complete":
        ps = {t["slot"]: t for t in identity["psSrvs"]}
        for resource in packet["shaderResources"]:
            if resource["stage"] == "ps":
                binding = ps.get(resource["slot"], {})
                check(all(resource[k] == binding.get(k) for k in ("width", "height", "resourceFormat", "viewFormat"))
                      and resource["levels"] == binding.get("mipLevels"), "Packet differs from selected shader resource identity.")


def inspect_row(report, row, index):
    ordinal = row["sequence"]
    capture = row.get("pixelCapture", {})
    entries = [capture[k] for k in ("drawPacket", "alphaWitness") if k in capture]
    check(len(entries) <= 1, "Multiple packet records for one native draw.")
    if not entries or entries[0].get("status") != "captured":
        raise Unavailable(str(entries[0].get("status", "missing_packet")) if entries else "No native packet stored.")
    native = entries[0]
    name = f"{report.name}.draw-{ordinal}.packet"
    check(native["file"] == name, "Packet filename differs from its report and ordinal.")
    path = report.parent / name
    if not path.exists():
        raise Unavailable("The referenced native packet file is absent.")
    check(path.is_file() and path.resolve() == path, "Expected a regular packet file in the native report directory.")
    raw = read_limited(path, MAX_PACKET)
    digest = sha256(raw).hexdigest()
    check(native.get("bytes", len(raw)) == len(raw) and native.get("sha256", digest) == digest,
          "Native packet length or digest mismatch.")
    if "inputPolicy" in native:
        check(valid_hash(native.get("sha256")), "Missing digest on a policy-tagged native packet.")
    packet = scan_packet(raw)
    check(packet["ordinal"] == ordinal and all(capture[k] == value for k, value in packet["crop"].items()),
          "Binary packet crop or draw ordinal differs from its native report.")
    check_bindings(row, native, packet)
    for resource in packet["shaderResources"]:
        matches = []
        if resource["mipSha256"]:
            key = (resource["storage"], resource["width"], resource["height"], resource["mipSha256"][0])
            start = resource["firstMip"]
            stop = resource["levels"] if resource["viewMipCount"] == END else start + resource["viewMipCount"]
            for candidate, hashes in index.get(key, ()):
                matches.append(dict(**candidate, allStoredMipsMatch=hashes == resource["mipSha256"],
                                    viewIncludesMip0=start == 0,
                                    allVisibleMipsMatch=hashes[start:stop] == resource["mipSha256"][start:stop]))
        resource["candidates"] = matches
    packet.update(file=name, sha256=digest, captureTimePacketDigest="sha256" in native)
    return packet


def review(manifest, report, ordinal=None):
    manifest, report = disk_path(manifest).resolve(strict=True), disk_path(report).resolve(strict=True)
    mraw, rraw = read_limited(manifest, MAX_JSON), read_limited(report, MAX_JSON)
    authored, doc = json.loads(mraw), json.loads(rraw)
    check(authored.get("schema") == "sqpack-avfx-texture-evidence-v1", "Unsupported authored texture manifest.")
    check(doc.get("api") == "D3D11", "Expected a native D3D11 draw report.")
    index, skipped = authored_index(authored["assets"])
    rows, selection_reason = selected_rows(doc, ordinal)
    packets, unavailable = [], []
    for row in rows:
        try:
            packets.append(inspect_row(report, row, index))
        except Unavailable as exc:
            unavailable.append({"ordinal": row["sequence"], "reason": str(exc)})
    resources = [r for p in packets for r in p["shaderResources"]]
    visible = [[c for c in r["candidates"] if c["viewIncludesMip0"] or c["allVisibleMipsMatch"]] for r in resources]
    matches = [candidates for candidates in visible if candidates]
    paths = sorted({c["texture"] for candidates in matches for c in candidates})
    if matches:
        status, reason = "matched", "Texture content matches the listed authored slots."
    elif not packets or not index or unavailable or skipped or any(r["storage"] is None for r in resources):
        status, reason = "unavailable", selection_reason or "Incomplete or unavailable comparable texture evidence."
    else:
        status, reason = "no_match", "No authored texture matched the stored typed mip content."
    return dict(schema="authored-bound-texture-join-v1", status=status, reason=reason,
                sourceReportSha256=sha256(rraw).hexdigest(), manifestSha256=sha256(mraw).hexdigest(),
                gameVersion=authored.get("gameVersion"), matchedBindings=len(matches), matchingTexturePaths=paths,
                skippedAuthoredSlots=skipped, unavailableDraws=unavailable, packets=packets,
                scope="Content matches are candidates for the listed shader bindings. Shared textures can belong to multiple effects. A single manifest cannot establish exclusive AVFX ownership or visible pixel contribution.")


def write_new(path, text):
    path = disk_path(path)
    path.parent.mkdir(parents=True, exist_ok=True)
    fd, name = tempfile.mkstemp(dir=path.parent)
    staged = Path(name)
    try:
        with os.fdopen(fd, "w", encoding="utf-8") as temp:
            temp.write(text)
        if os.name == "nt":
            os.rename(staged, path)  # Win32 rename fails if the destination exists.
        else:
            os.link(staged, path)
    finally:
        staged.unlink(missing_ok=True)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("manifest", type=Path)
    parser.add_argument("report", type=Path)
    parser.add_argument("--ordinal", type=int)
    parser.add_argument("-o", "--output", type=Path)
    args = parser.parse_args()
    try:
        result = review(args.manifest, args.report, args.ordinal)
        output = json.dumps(result, indent=2, allow_nan=False) + "\n"
        if args.output:
            write_new(args.output, output)
        else:
            sys.stdout.write(output)
    except (OSError, ValueError, TypeError, KeyError, struct.error) as exc:
        parser.exit(1, f"Texture verification failed: {exc}\n")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
