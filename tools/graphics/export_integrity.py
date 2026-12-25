"""0.7.1: integrity of the layer files in a generic export folder.

Three states per format, so a damaged file is never reported as "already
exported":

  found     the expected files are there and pass a light structural check
            (exact EXR names and headers; MP4/MOV box structure and length;
            sizes equal the recorded ones when a record exists). No decoding.
  verified  a full check passed: SHA-256 equals the record, or, for exports
            written before 0.7.1 (no record), every EXR header parses and each
            video decodes to the expected frame count.
  damaged   something is missing, extra, misnamed, truncated or different.
  missing   none of the format's files exist.

New exports store {relative path: [size, sha256]} for every layer file in
sequence.json ("integrity"). The light check runs whenever the list of old
recordings is opened; the full check only when the user asks to verify.
"""
import hashlib
import os
from pathlib import Path
import struct

import recording_name
import video_layers

INTEGRITY_SCHEMA = "export-integrity/1"
EXR_MAGIC = b"\x76\x2f\x31\x01"
EXR_LAYERS = (("01-multiply", "multiply"), ("02-add", "add"))


def expected_files(fmt, frames, name=None):
    """Relative paths (POSIX) of every layer file a format consists of."""
    if fmt == "exr":
        return [f"{folder}/{prefix}_{i:06}.exr" for folder, prefix in EXR_LAYERS for i in range(1, frames + 1)]
    return list(video_layers.video_paths(fmt, name).values())


def sha256_file(path, chunk=4 << 20):
    digest = hashlib.sha256()
    with open(path, "rb") as stream:
        while block := stream.read(chunk):
            digest.update(block)
    return digest.hexdigest()


def record(folder, formats, frames, name=None):
    """Integrity record for the given formats of a freshly written folder."""
    files = {}
    for fmt in formats:
        for rel in expected_files(fmt, frames, name):
            path = Path(folder) / rel
            files[rel] = [path.stat().st_size, sha256_file(path)]
    return {"schema": INTEGRITY_SCHEMA, "files": files}


def merge(old, new, replaced_formats, frames, name=None):
    """Keep the old record for untouched formats, take the new one for replaced formats."""
    drop = {rel for fmt in replaced_formats for rel in expected_files(fmt, frames, name)}
    files = {rel: v for rel, v in ((old or {}).get("files") or {}).items() if rel not in drop}
    files.update((new or {}).get("files") or {})
    return {"schema": INTEGRITY_SCHEMA, "files": dict(sorted(files.items()))}


def _recorded(report):
    integrity = report.get("integrity")
    if isinstance(integrity, dict) and integrity.get("schema") == INTEGRITY_SCHEMA:
        return integrity.get("files") or {}
    return None


def mp4_boxes(path):
    """Top-level ISO-BMFF / QuickTime boxes; raises ValueError if the file does not end on a box boundary."""
    size_total = os.path.getsize(path)
    boxes, offset = [], 0
    with open(path, "rb") as stream:
        while offset < size_total:
            stream.seek(offset)
            header = stream.read(8)
            if len(header) < 8:
                raise ValueError("文件在盒子头部被截断")
            size, kind = struct.unpack(">I4s", header)
            if size == 1:
                large = stream.read(8)
                if len(large) < 8:
                    raise ValueError("文件在盒子头部被截断")
                size = struct.unpack(">Q", large)[0]
            elif size == 0:
                size = size_total - offset
            if size < 8 or offset + size > size_total:
                raise ValueError(f"{kind.decode('latin-1')} 盒子超出文件末尾（文件被截断）")
            boxes.append(kind.decode("latin-1"))
            offset += size
    return boxes


def _light_file(path, rel, recorded):
    """Return a problem description, or None if the file passes the light check."""
    if not path.is_file():
        return "缺少"
    size = path.stat().st_size
    if recorded is not None and rel in recorded and recorded[rel][0] != size:
        return f"大小 {size} 字节，与记录的 {recorded[rel][0]} 不符"
    if rel.endswith(".exr"):
        with open(path, "rb") as stream:
            if stream.read(4) != EXR_MAGIC:
                return "不是 EXR 文件"
        return None
    try:
        boxes = mp4_boxes(path)
    except ValueError as exc:
        return str(exc)
    if "moov" not in boxes or "mdat" not in boxes:
        return "缺少视频索引或数据（moov/mdat）"
    return None


def check(folder, report, fmt, full=False, ffmpeg=None):
    """(state, detail) for one format of an export folder."""
    folder = Path(folder)
    frames = len(report.get("sourceFrames", []))
    if frames <= 0:
        return "damaged", "导出记录中没有帧"
    expected = expected_files(fmt, frames, recording_name.media_name(report))
    recorded = _recorded(report)
    present = [rel for rel in expected if (folder / rel).is_file()]
    if not present:
        return "missing", ""
    problems = []
    if fmt == "exr":
        wanted = set(expected)
        for directory, _ in EXR_LAYERS:
            if (folder / directory).is_dir():
                extra = sorted(f"{directory}/{p.name}" for p in (folder / directory).iterdir()
                               if p.suffix.lower() == ".exr" and f"{directory}/{p.name}" not in wanted)
                if extra:
                    problems.append(f"多出 {len(extra)} 个不属于本次导出的文件（如 {extra[0]}）")
    missing = [rel for rel in expected if rel not in present]
    if missing:
        problems.append(f"缺少 {len(missing)} 个文件（如 {missing[0]}）")
    for rel in present:
        problem = _light_file(folder / rel, rel, recorded)
        if problem and problem != "缺少":
            problems.append(f"{rel}：{problem}")
            break
    if problems:
        return "damaged", "；".join(problems)
    if not full:
        return "found", "大小与记录一致" if recorded and all(rel in recorded for rel in expected) else "旧版导出，未记录摘要"
    if recorded is not None and all(rel in recorded for rel in expected):
        for rel in expected:
            if sha256_file(folder / rel) != recorded[rel][1]:
                return "damaged", f"{rel}：SHA-256 与记录不符"
        return "verified", "SHA-256 与记录一致"
    # Exports from before 0.7.1 carry no digests: decode instead.
    if fmt == "exr":
        import OpenEXR
        for rel in expected:
            try:
                with OpenEXR.File(str(folder / rel), header_only=True) as image:
                    image.header()
            except Exception as exc:  # the OpenEXR binding raises plain RuntimeError
                return "damaged", f"{rel}：EXR 头无法读取（{exc}）"
        return "verified", "旧版导出：全部 EXR 头可读取"
    if ffmpeg is None:
        return "found", "旧版导出，未记录摘要；没有 ffmpeg，无法解码核验"
    ticks = len(report.get("timelineSourceIndices") or [])
    for rel in expected:
        try:
            count = video_layers.count_frames(ffmpeg, folder / rel)
        except ValueError as exc:
            return "damaged", str(exc)
        if ticks and count != ticks:
            return "damaged", f"{rel}：解码得到 {count} 帧，应为 {ticks} 帧"
    return "verified", "旧版导出：解码帧数正确"


def check_all(folder, report, full=False, ffmpeg=None):
    return {fmt: dict(zip(("state", "detail"), check(folder, report, fmt, full, ffmpeg)))
            for fmt in video_layers.ALL_FORMATS}
