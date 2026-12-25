"""What a capture folder holds that no export needs, and removing it (0.8.0).

Two kinds, each only when the user asks for it:

* ``verification``: the single frames taken while an effect is verified. A new start of the game
  verifies again, so those of a game that has ended are never read again.
* ``diagnostics``: the reference pictures (``.fanref``, ``.fanstage``) inside the archives of
  recordings. Only ``compare_reference.py`` reads them, exports do not.

Recordings themselves, exports and anything not recognized for certain are left alone.
"""
import ctypes
import json
import os
from pathlib import Path
import re
import time

import raw_pack

KINDS = ("verification", "diagnostics")
CAPTURE = re.compile(r"(?P<report>draws-(?P<pid>\d+)-\d+(?:-shot-\d+)?\.json)(?P<rest>.*)")
CAPTURE_PARTS = re.compile(r"|\.arm|\.ready\.json|\.swapchain\.[a-z0-9]+")
SETTLED_SECONDS = 3600
HEAD_BYTES = 4096


def _running(pid):
    kernel = ctypes.WinDLL("kernel32", use_last_error=True)
    kernel.OpenProcess.restype = ctypes.c_void_p
    handle = kernel.OpenProcess(0x1000, False, pid)   # PROCESS_QUERY_LIMITED_INFORMATION
    if not handle:
        return ctypes.get_last_error() != 87          # invalid parameter: no such process
    code = ctypes.c_ulong()
    known = kernel.GetExitCodeProcess(ctypes.c_void_p(handle), ctypes.byref(code))
    kernel.CloseHandle(ctypes.c_void_p(handle))
    return not known or code.value == 259             # STILL_ACTIVE


def _is_verification_frame(report):
    with report.open("rb") as f:
        head = f.read(HEAD_BYTES)
    return head.lstrip()[:1] == b"{" and b'"schema"' not in head and \
        re.search(rb'"captureMode"\s*:\s*"manual"', head) is not None


def verification_frames(folder, now=None):
    """Groups of files, one group per frame; the report comes last."""
    now = time.time() if now is None else now
    groups, others = {}, set()
    with os.scandir(folder) as entries:
        for entry in entries:
            if not entry.is_file(follow_symlinks=False):
                others.add(entry.name)
            elif match := CAPTURE.fullmatch(entry.name):
                stat = entry.stat()
                groups.setdefault(match["report"], {})[match["rest"]] = (stat.st_size, stat.st_mtime)
    running, chosen = {}, []
    for report, parts in sorted(groups.items()):
        pid = int(CAPTURE.fullmatch(report)["pid"])
        if "" not in parts or not all(CAPTURE_PARTS.fullmatch(rest) for rest in parts) or \
                report.removesuffix(".json") + "-review" in others or \
                now - max(changed for _, changed in parts.values()) < SETTLED_SECONDS:
            continue
        if pid not in running:
            running[pid] = _running(pid)
        try:
            if running[pid] or not _is_verification_frame(folder / report):
                continue
        except OSError:
            continue
        chosen.append(([folder / (report + rest) for rest in sorted(parts, reverse=True)], sum(size for size, _ in parts.values())))
    return chosen


def _recordings(folder):
    for index in sorted(folder.glob("draws-*.json")):
        match = CAPTURE.fullmatch(index.name)
        if match is None or match["rest"]:
            continue
        archive = raw_pack.pack_path(index)
        yield index, archive if archive.exists() else None


def scan(folder):
    folder = Path(folder).resolve(strict=True)
    frames = verification_frames(folder)
    result = {"schema": "vfx-recorder-space-v1",
              "verification": {"count": len(frames), "bytes": sum(size for _, size in frames)},
              "diagnostics": {"count": 0, "bytes": 0},
              "archives": {"count": 0, "bytes": 0}, "loose": {"count": 0, "bytes": 0}, "unreadable": 0}

    def add(kind, size):
        result[kind]["count"] += 1
        result[kind]["bytes"] += size
    loose = {}
    for path in folder.glob("draws-*.json.frame-*"):
        if match := raw_pack.FRAME.fullmatch(path.name):
            loose[match["index"]] = loose.get(match["index"], 0) + path.stat().st_size
    for size in loose.values():
        add("loose", size)
    for _, archive in _recordings(folder):
        if archive is None:
            continue
        add("archives", archive.stat().st_size)
        try:
            extra = raw_pack.diagnostic_bytes(archive)
        except (OSError, ValueError):
            result["unreadable"] += 1
            continue
        if extra:
            add("diagnostics", extra)
    return result


def clean(folder, kinds, callback=None, log=print):
    """Remove the chosen kinds. Stopping at any point keeps every recording readable."""
    folder = Path(folder).resolve(strict=True)
    if not kinds or set(kinds) - set(KINDS):
        raise ValueError("没有选择要清理的内容。")
    result = {"freedBytes": 0, "verification": 0, "diagnostics": 0, "failed": 0, "errors": []}

    def failed(name, error):
        result["failed"] += 1
        if len(result["errors"]) < 5:
            result["errors"].append(f"{name}: {error}")
        log(f"  未清理 {name}：{error}")
    if "verification" in kinds:
        frames = verification_frames(folder)
        for done, (paths, _) in enumerate(frames, 1):
            try:
                for path in paths:
                    size = path.stat().st_size
                    path.unlink()
                    result["freedBytes"] += size
                result["verification"] += 1
            except OSError as error:
                failed(paths[-1].name, error)
            if callback and (done % 20 == 0 or done == len(frames)):
                callback("verification", done, len(frames))
    if "diagnostics" in kinds:
        packed = [index for index, archive in _recordings(folder) if archive]
        for i, index in enumerate(packed, 1):
            try:
                freed = raw_pack.drop_diagnostics(index)
            except (OSError, ValueError) as error:
                failed(index.name, error)
            else:
                result["freedBytes"] += freed
                result["diagnostics"] += bool(freed)
            if callback:
                callback("diagnostics", i, len(packed))
    return result
