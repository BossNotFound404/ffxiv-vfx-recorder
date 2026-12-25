"""Lossless archive for the per-frame native payloads of one recording (0.6).

A recording index ``X.json`` names frame files ``X.json.frame-N.fanop`` and, for a
0.8.0-dev take with the same-frame reference, ``X.json.frame-N.fanref`` (and ``.fanstage`` for the experimental
stage window) for the
frames whose reference was captured. After a successful export all of them can
be folded into ``X.json.fanpack``:

    b"FANPACK1" | compressed frames ... | table JSON | u64 table offset | u64 table length | b"FANPKEND"

Each frame is byte-shuffled (low bytes, then high bytes of the half floats) and
deflated. The table records the original size and SHA-256 of every frame, so a
frame read back from the archive is byte-identical or rejected.

Crash safety: the archive is written to ``.fanpack.partial`` and every frame is
read back and checked against the original bytes before the partial file is
renamed. Originals are deleted only after that rename. Any interruption before
the rename leaves the originals untouched (the stale partial is discarded next
time); any interruption after it leaves a verified archive, and the next run
simply finishes deleting. Readers prefer an original file when it exists and
otherwise read the archive, so every intermediate state stays exportable.

The reference pictures can be taken out of an archive later (``drop_diagnostics``); its table
then says ``diagnosticsRemoved``. The index stays as it was recorded and exports are the same.

R9f: packing, unpacking and deleting one recording exclude each other, also
between programs (two game clients, or the plugin and a command line).
"""
from concurrent.futures import ThreadPoolExecutor
from contextlib import closing, contextmanager
from functools import lru_cache, wraps
import hashlib
import json
import msvcrt
import os
from pathlib import Path
import re
import shutil
import struct
import time
import zlib

import frame_threads

MAGIC, END = b"FANPACK1", b"FANPKEND"
TAIL = struct.Struct("<QQ8s")
SCHEMA = "fanop-raw-pack-v1"
CODEC = "shuffle2-deflate1"
DELETED_SCHEMA = "fanop-raw-deleted-v1"
RECORDING_SCHEMAS = ("generic-native-operation-sequence-v1", "fan-native-operation-sequence-v2",
                     "tower-native-operation-sequence-v1")
FRAME = re.compile(r"(?P<index>.+\.json)\.frame-(?P<n>\d+)\.(?:fanop|fanref|fanstage)")
HEADER_BYTES = 32
DIAGNOSTIC = (".fanref", ".fanstage")   # read by compare_reference.py only


class RawDataDeleted(ValueError):
    pass


class RawDataBusy(ValueError):
    pass


@contextmanager
def exclusive(path, what):
    """Hold ``path`` as a lock for this block, or raise RawDataBusy at once.

    The lock is the open file's byte range, which Windows gives up with the process:
    a lock file left behind by a crash or a power cut blocks nothing.
    """
    try:
        handle = os.open(path, os.O_CREAT | os.O_RDWR | os.O_BINARY)
    except PermissionError:   # being removed by its last holder right now
        raise RawDataBusy(f"{what}正在被另一个程序处理，请稍后再试。") from None
    try:
        try:
            msvcrt.locking(handle, msvcrt.LK_NBLCK, 1)
        except OSError:
            raise RawDataBusy(f"{what}正在被另一个程序处理，请稍后再试。") from None
        yield
    finally:
        os.close(handle)
        try:
            os.unlink(path)   # refused by Windows while anyone else has it open
        except OSError:
            pass


def _alone(work):
    """Run ``work(index, ...)`` while no other program changes the same raw data."""
    @wraps(work)
    def run(index, *args, **kwargs):
        index = Path(index).resolve(strict=True)
        with exclusive(index.with_name(index.name + ".raw-lock"), "这次录制的原始数据"):
            return work(index, *args, **kwargs)
    return run


def pack_path(index):
    return index.with_name(index.name + ".fanpack")


def deleted_marker(index):
    return index.with_name(index.name + ".raw-deleted.json")


def _shuffle(data):
    body = data[HEADER_BYTES:]
    return data[:HEADER_BYTES] + body[0::2] + body[1::2]


def _unshuffle(data, size):
    body = memoryview(data)[HEADER_BYTES:]
    n = size - HEADER_BYTES
    if len(body) != n:
        raise ValueError("Archived frame has the wrong length.")
    out = bytearray(size)
    out[:HEADER_BYTES] = data[:HEADER_BYTES]
    half = (n + 1) // 2
    out[HEADER_BYTES::2] = body[:half]
    out[HEADER_BYTES + 1::2] = body[half:]
    return bytes(out)


def _encode(data):
    return zlib.compress(_shuffle(data), 1)


def _decode(blob, size):
    try:
        data = zlib.decompress(blob)
    except zlib.error as error:
        raise ValueError(f"Archived frame is damaged: {error}") from None
    return _unshuffle(data, size)


def _read_table(path):
    with path.open("rb") as f:
        if f.read(len(MAGIC)) != MAGIC:
            raise ValueError(f"Not a raw frame archive: {path.name}")
        size = f.seek(0, os.SEEK_END)
        if size < len(MAGIC) + TAIL.size:
            raise ValueError(f"Raw frame archive is incomplete: {path.name}")
        f.seek(size - TAIL.size)
        offset, length, end = TAIL.unpack(f.read(TAIL.size))
        if end != END or offset < len(MAGIC) or offset + length + TAIL.size != size:
            raise ValueError(f"Raw frame archive is incomplete: {path.name}")
        f.seek(offset)
        table = json.loads(f.read(length))
    if not isinstance(table, dict) or table.get("schema") != SCHEMA or table.get("codec") != CODEC:
        raise ValueError(f"Unsupported raw frame archive: {path.name}")
    _check_entries(table.get("frames"), offset, path.name)
    return table


def _check_entries(entries, data_end, archive):
    """Every reader may rely on the table's types and ranges (a damaged table is a ValueError)."""
    if not isinstance(entries, list):
        raise ValueError(f"Damaged raw frame archive table: {archive}")
    names = set()
    for entry in entries:
        ok = isinstance(entry, dict) and isinstance(entry.get("file"), str) and \
            all(type(entry.get(k)) is int for k in ("offset", "length", "bytes")) and \
            isinstance(entry.get("sha256"), str) and re.fullmatch("[0-9a-f]{64}", entry["sha256"]) and \
            entry["offset"] >= len(MAGIC) and entry["length"] > 0 and \
            entry["offset"] + entry["length"] <= data_end and entry["bytes"] >= HEADER_BYTES and \
            entry["file"] not in names
        if not ok:
            raise ValueError(f"Damaged raw frame archive table: {archive}")
        names.add(entry["file"])


@lru_cache(maxsize=8)
def _cached_table(path, mtime_ns, size):
    table = _read_table(Path(path))
    return {entry["file"]: entry for entry in table["frames"]}, table


def _archive_entry(frame_path):
    match = FRAME.fullmatch(frame_path.name)
    if not match:
        return None, None
    archive = frame_path.with_name(match["index"] + ".fanpack")
    try:
        stat = archive.stat()
    except FileNotFoundError:
        return None, None
    entries, _ = _cached_table(str(archive), stat.st_mtime_ns, stat.st_size)
    return archive, entries.get(frame_path.name)


def _missing(frame_path):
    match = FRAME.fullmatch(frame_path.name)
    if match and deleted_marker(frame_path.with_name(match["index"])).exists():
        raise RawDataDeleted("这次录制的原始数据已在导出后删除，无法重新导出。")
    raise ValueError(f"Missing or mismatched frame payload: {frame_path.name}")


def frame_version(frame_path):
    """Changes when the payload behind this name is replaced, damaged or moved into the archive."""
    match = FRAME.fullmatch(frame_path.name)
    sources = [("file", frame_path)]
    if match:
        sources.append(("pack", frame_path.with_name(match["index"] + ".fanpack")))
    for kind, path in sources:
        try:
            stat = path.stat()
        except FileNotFoundError:
            continue
        return kind, stat.st_size, stat.st_mtime_ns
    return "missing", 0, 0


def frame_size(frame_path):
    """Size of the original frame payload, from the file or the archive."""
    try:
        return frame_path.stat().st_size
    except FileNotFoundError:
        pass
    _, entry = _archive_entry(frame_path)
    if entry is None:
        _missing(frame_path)
    return entry["bytes"]


def frame_bytes(frame_path):
    """Original payload bytes of a frame, verified when read from the archive."""
    try:
        return frame_path.read_bytes()
    except FileNotFoundError:
        pass
    archive, entry = _archive_entry(frame_path)
    if entry is None:
        _missing(frame_path)
    with archive.open("rb") as f:
        f.seek(entry["offset"])
        blob = f.read(entry["length"])
    data = _decode(blob, entry["bytes"])
    if hashlib.sha256(data).hexdigest() != entry["sha256"]:
        raise ValueError(f"Archived frame failed its checksum: {frame_path.name}")
    return data


def _frames(index):
    """Frame names and sizes the index promises, without schema-specific checks."""
    raw = index.read_bytes()
    record = json.loads(raw)
    if not isinstance(record, dict) or record.get("schema") not in RECORDING_SCHEMAS or not isinstance(record.get("frames"), list):
        raise ValueError(f"Not a native operation recording: {index.name}")
    names = []
    for i, frame in enumerate(record["frames"]):
        name = f"{index.name}.frame-{i}.fanop"
        if not isinstance(frame, dict) or frame.get("file") != name or type(frame.get("bytes")) is not int or frame["bytes"] < HEADER_BYTES:
            raise ValueError(f"Unexpected frame entry {i} in {index.name}")
        names.append((name, frame["bytes"]))
        if "referenceFile" in frame:
            # 0.8.0-dev: the same-frame reference shares the frame's number.
            ref = f"{index.name}.frame-{i}.fanref"
            if frame["referenceFile"] != ref or type(frame.get("referenceBytes")) is not int or frame["referenceBytes"] < HEADER_BYTES:
                raise ValueError(f"Unexpected reference entry {i} in {index.name}")
            names.append((ref, frame["referenceBytes"]))
        if "stageFile" in frame:
            # Experimental rule C stage window (":ref-stage"), same numbering.
            stage = f"{index.name}.frame-{i}.fanstage"
            if frame["stageFile"] != stage or type(frame.get("stageBytes")) is not int or frame["stageBytes"] < HEADER_BYTES:
                raise ValueError(f"Unexpected stage entry {i} in {index.name}")
            names.append((stage, frame["stageBytes"]))
    return names, hashlib.sha256(raw).hexdigest()


def _progress(callback, phase, done, total):
    if callback:
        callback(phase, done, total)


def _workers(names, most=frame_threads.MOST):
    """Threads for compressing or checking: either takes up to four times the largest frame."""
    return frame_threads.workers(4 * max((size for _, size in names), default=0), most)


def _verify_archive(index, archive, names, index_sha, callback=None, phase="verify"):
    table = _read_table(archive)
    entries = {e["file"]: e for e in table["frames"]}
    if table.get("diagnosticsRemoved") is True:
        names = [(name, size) for name, size in names if not name.endswith(DIAGNOSTIC)]
    if table.get("index") != index.name or table.get("indexSha256") != index_sha or len(entries) != len(names):
        raise ValueError(f"The archive does not belong to this recording index: {archive.name}")

    def check(item):
        name, size = item
        entry = entries.get(name)
        if entry is None or entry["bytes"] != size:
            raise ValueError(f"The archive is missing frame {name}")
        with archive.open("rb") as f:
            f.seek(entry["offset"])
            blob = f.read(entry["length"])
        if hashlib.sha256(_decode(blob, size)).hexdigest() != entry["sha256"]:
            raise ValueError(f"Archived frame failed its checksum: {name}")
        original = index.parent / name
        if original.exists() and hashlib.sha256(original.read_bytes()).hexdigest() != entry["sha256"]:
            raise ValueError(f"Archived frame differs from the original file: {name}")

    # Closed before anything is renamed or deleted: no thread has a file open then.
    with closing(frame_threads.in_order(check, names, _workers(names))) as checked:
        for done, _ in enumerate(checked, 1):
            _progress(callback, phase, done, len(names))
    return entries


def _remove_originals(index, names):
    removed = 0
    for name, _ in names:
        try:
            (index.parent / name).unlink()
            removed += 1
        except FileNotFoundError:
            pass
    return removed


@_alone
def pack(index, callback=None, workers=None, interrupt_after=None):
    """Fold the frames of ``index`` into a verified archive, then delete them.

    Returns a summary dict. Idempotent: an existing verified archive is reused.
    ``interrupt_after`` is a test hook that raises after that many frames.
    """
    index = Path(index).resolve(strict=True)
    names, index_sha = _frames(index)
    archive, partial = pack_path(index), pack_path(index).with_name(pack_path(index).name + ".partial")
    started = time.perf_counter()
    if partial.exists():
        partial.unlink()
    raw_bytes = 0
    if archive.exists():
        entries = _verify_archive(index, archive, names, index_sha, callback)
        # Reference pictures that were cleaned out of the archive and put back by hand are only in their files.
        removed = _remove_originals(index, [item for item in names if item[0] in entries])
        return {"archive": archive.name, "frames": len(names), "resumed": True, "removedOriginals": removed,
                "rawBytes": sum(e["bytes"] for e in entries.values()), "archiveBytes": archive.stat().st_size,
                "seconds": round(time.perf_counter() - started, 3)}
    for name, size in names:
        path = index.parent / name
        try:
            actual = path.stat().st_size
        except FileNotFoundError:
            raise ValueError(f"Frame {name} is missing; nothing was changed.") from None
        if actual != size:
            raise ValueError(f"Frame {name} has an unexpected size; nothing was changed.")
        raw_bytes += size
    free = shutil.disk_usage(index.parent).free
    if free < raw_bytes // 2 + (256 << 20):
        raise ValueError(f"磁盘剩余空间不足以安全压缩（需要约 {raw_bytes // 2 >> 20} MB）。")
    table = {"schema": SCHEMA, "codec": CODEC, "index": index.name, "indexSha256": index_sha, "frames": []}

    def encode(item):
        name, size = item
        data = (index.parent / name).read_bytes()
        if len(data) != size:
            raise ValueError(f"Frame {name} changed while compressing.")
        return name, size, hashlib.sha256(data).hexdigest(), _encode(data)

    workers = workers or _workers(names, 8)
    try:
        with partial.open("wb") as out, ThreadPoolExecutor(workers) as pool:
            out.write(MAGIC)
            # Bounded look-ahead keeps peak memory near workers * largest frame.
            pending, done = [], 0
            items = iter(names)
            for item in items:
                pending.append(pool.submit(encode, item))
                if len(pending) < workers * 2:
                    continue
                done = _drain(pending.pop(0), out, table, done, len(names), callback, interrupt_after)
            for future in pending:
                done = _drain(future, out, table, done, len(names), callback, interrupt_after)
            body = json.dumps(table, separators=(",", ":")).encode()
            offset = out.tell()
            out.write(body)
            out.write(TAIL.pack(offset, len(body), END))
            out.flush()
            os.fsync(out.fileno())
        _verify_archive(index, partial, names, index_sha, callback)
        os.replace(partial, archive)
    except BaseException:
        try:
            partial.unlink()
        except FileNotFoundError:
            pass
        raise
    removed = _remove_originals(index, names)
    return {"archive": archive.name, "frames": len(names), "resumed": False, "removedOriginals": removed,
            "rawBytes": raw_bytes, "archiveBytes": archive.stat().st_size,
            "seconds": round(time.perf_counter() - started, 3)}


def _drain(future, out, table, done, total, callback, interrupt_after):
    name, size, digest, blob = future.result()
    table["frames"].append({"file": name, "offset": out.tell(), "length": len(blob), "bytes": size, "sha256": digest})
    out.write(blob)
    done += 1
    if interrupt_after is not None and done >= interrupt_after:
        raise KeyboardInterrupt("simulated interruption")
    _progress(callback, "compress", done, total)
    return done


@_alone
def unpack(index, callback=None):
    """Restore every original frame file and remove the archive."""
    index = Path(index).resolve(strict=True)
    names, index_sha = _frames(index)
    archive = pack_path(index)
    if not archive.exists():
        missing = [n for n, _ in names if not (index.parent / n).exists()]
        if missing:
            raise ValueError(f"No archive and {len(missing)} frames are missing.")
        return {"frames": len(names), "restored": 0}
    entries = _verify_archive(index, archive, names, index_sha, callback)
    if len(entries) != len(names):
        raise ValueError("这次录制的核对用参考画面已经清理，不能再解压成单独的文件。重新导出不受影响。")
    restored = 0
    with archive.open("rb") as f:
        for done, (name, size) in enumerate(names, 1):
            target = index.parent / name
            if target.exists():
                continue
            entry = entries[name]
            f.seek(entry["offset"])
            data = _decode(f.read(entry["length"]), size)
            if hashlib.sha256(data).hexdigest() != entry["sha256"]:
                raise ValueError(f"Archived frame failed its checksum: {name}")
            temp = target.with_name(target.name + ".partial")
            with temp.open("wb") as out:
                out.write(data)
                out.flush()
                os.fsync(out.fileno())   # the archive goes away below
            os.replace(temp, target)
            restored += 1
            _progress(callback, "restore", done, len(names))
    archive.unlink()
    return {"frames": len(names), "restored": restored}


@_alone
def delete_raw(index, expected_sha256=None):
    """Delete originals and archive; keep the index and a marker listing checksums.

    ``expected_sha256`` names the index that was just exported; any other is refused.
    A file that cannot be deleted raises OSError after the rest is gone. While the whole
    recording can still be read, no marker says that it was deleted.
    """
    index = Path(index).resolve(strict=True)
    names, index_sha = _frames(index)
    archive = pack_path(index)
    if expected_sha256 is not None and index_sha != expected_sha256:
        raise ValueError("录制记录和刚导出的不是同一份，没有删除原始数据。")
    marker, sums, freed, failed = deleted_marker(index), {}, 0, []
    try:   # an earlier deletion that could not finish
        earlier = json.loads(marker.read_bytes())
        if earlier["indexSha256"] == index_sha:
            sums.update(earlier["frameSha256"])
    except (OSError, ValueError, KeyError, TypeError):
        pass
    if archive.exists():
        table = _read_table(archive)
        if table.get("index") != index.name or table.get("indexSha256") != index_sha:
            raise ValueError(f"压缩包不属于这次录制，没有删除原始数据：{archive.name}")
        sums.update({e["file"]: e["sha256"] for e in table["frames"]})
    for name, _ in names:
        path = index.parent / name
        if name not in sums and path.exists():
            sums[name] = hashlib.sha256(path.read_bytes()).hexdigest()
    temp = marker.with_name(marker.name + ".tmp")
    temp.write_text(json.dumps({"schema": DELETED_SCHEMA, "index": index.name, "indexSha256": index_sha,
                                  "deletedUtc": time.strftime("%Y-%m-%dT%H:%M:%SZ", time.gmtime()),
                                  "frameSha256": sums}, indent=1) + "\n", encoding="utf-8")
    os.replace(temp, marker)
    originals = [index.parent / name for name, _ in names]
    for path in [*originals, archive]:   # the archive last: until then everything can be read
        try:
            size = path.stat().st_size
            path.unlink()
            freed += size
        except FileNotFoundError:
            pass
        except OSError:
            failed.append(path.name)
    if failed:
        if archive.exists() or all(path.exists() for path in originals):
            marker.unlink(missing_ok=True)
        raise OSError(f"有 {len(failed)} 个原始数据文件没能删除，可能正被其他程序占用：{failed[0]}")
    return {"frames": len(names), "freedBytes": freed}


def diagnostic_bytes(archive):
    """What the reference pictures take in this archive, with an unfinished copy of it."""
    partial = archive.with_name(archive.name + ".partial")
    return sum(e["length"] for e in _read_table(archive)["frames"] if e["file"].endswith(DIAGNOSTIC)) + \
        (partial.stat().st_size if partial.exists() else 0)


@_alone
def drop_diagnostics(index):
    """Take the reference pictures out of the archive of ``index``; returns the bytes freed.

    The frames are copied as they are into a new archive, which is read back in full and checked
    before it takes the place of the old one: until then the old one is complete.
    """
    index = Path(index).resolve(strict=True)
    archive = pack_path(index)
    partial = archive.with_name(archive.name + ".partial")
    freed = 0
    if partial.exists():
        freed = partial.stat().st_size
        partial.unlink()
    table = _read_table(archive)
    kept = [e for e in table["frames"] if not e["file"].endswith(DIAGNOSTIC)]
    if len(kept) == len(table["frames"]):
        return freed
    names, index_sha = _frames(index)
    if any((index.parent / name).exists() for name, _ in names):
        raise ValueError("这次录制还没有压缩完，请先压缩旧录制。")
    before, needed = archive.stat().st_size, sum(e["length"] for e in kept)
    if shutil.disk_usage(index.parent).free < needed + (256 << 20):
        raise ValueError(f"磁盘剩余空间不足（需要约 {(needed >> 20) + 256} MB）。")
    small = {**table, "diagnosticsRemoved": True, "frames": []}
    try:
        with archive.open("rb") as source, partial.open("wb") as out:
            out.write(MAGIC)
            for entry in kept:
                source.seek(entry["offset"])
                blob = source.read(entry["length"])
                small["frames"].append({**entry, "offset": out.tell()})
                out.write(blob)
            body = json.dumps(small, separators=(",", ":")).encode()
            offset = out.tell()
            out.write(body)
            out.write(TAIL.pack(offset, len(body), END))
            out.flush()
            os.fsync(out.fileno())
        _verify_archive(index, partial, names, index_sha)
        after = partial.stat().st_size
        os.replace(partial, archive)
    except BaseException:
        try:
            partial.unlink()
        except FileNotFoundError:
            pass
        raise
    return freed + before - after


def compact_folder(folder, callback=None, log=print):
    """Archive every finished recording in ``folder`` whose frames are all present."""
    folder = Path(folder).resolve(strict=True)
    summary = {"packed": 0, "resumed": 0, "skipped": 0, "rawBytes": 0, "archiveBytes": 0, "errors": []}
    candidates = []
    for index in sorted(folder.glob("*.json")):
        if index.name.endswith(".raw-deleted.json"):
            continue
        try:
            names, _ = _frames(index)
        except (ValueError, json.JSONDecodeError, UnicodeDecodeError, OSError):
            continue
        if not names:
            continue
        have_archive = pack_path(index).exists()
        present = [n for n, _ in names if (index.parent / n).exists()]
        if not present:
            continue
        if len(present) != len(names) and not have_archive:
            summary["skipped"] += 1
            log(f"跳过（原始帧不完整）：{index.name}")
            continue
        candidates.append(index)
    for i, index in enumerate(candidates, 1):
        log(f"[{i}/{len(candidates)}] {index.name}")
        step = None
        if callback:
            def step(phase, done, total, i=i):
                callback(f"{i}/{len(candidates)} {phase}", done, total)
        try:
            result = pack(index, step)
        except (ValueError, OSError) as error:
            summary["errors"].append(f"{index.name}: {error}")
            log(f"  未压缩：{error}")
            continue
        summary["resumed" if result["resumed"] else "packed"] += 1
        summary["rawBytes"] += result["rawBytes"]
        summary["archiveBytes"] += result["archiveBytes"]
    return summary
