"""Deleting takes: the export and everything its recording left, into the recycle bin (0.8.0).

Afterwards it is as if the take had never been recorded. Only what a scan of the library lists
can be deleted. Nothing is deleted for good: what the recycle bin does not take stays where it is.
"""
import ctypes
from ctypes import wintypes
import json
import os
from pathlib import Path

import recording_name
import space

MAX_PATH = 259   # the shell takes no longer ones


def leftovers(folder):
    """{index name: [paths]} of what recordings left in a capture folder: index, frames, notes, reviews."""
    found, reviews = {}, []
    try:
        entries = list(os.scandir(folder))
    except OSError:
        return {}
    for entry in entries:
        match = space.CAPTURE.fullmatch(entry.name)
        if match and match["rest"][:1] in ("", ".") and entry.is_file(follow_symlinks=False):
            found.setdefault(match["report"], []).append(Path(entry.path))
        elif entry.name.endswith("-review") and entry.is_dir(follow_symlinks=False):
            reviews.append(entry)
    for entry in reviews:
        report = entry.name.removesuffix("-review") + ".json"
        if report in found:
            found[report].append(Path(entry.path))
    return found


def size_of(path):
    path = Path(path)
    if not path.is_dir():
        return path.stat().st_size
    return sum((Path(at) / name).stat().st_size for at, _, names in os.walk(path) for name in names)


def add_sizes(rows):
    """What deleting each row of a scan would move away, in bytes."""
    known = {}
    for row in rows:
        try:
            row["bytes"] = sum(size_of(path) for path in _paths(row, known))
        except OSError:
            row["bytes"] = 0


def _paths(row, known):
    paths = [Path(row["folder"])] if Path(row["folder"]).is_dir() else []
    if row["index"]:
        index = Path(row["index"])
        if index.parent not in known:
            known[index.parent] = leftovers(index.parent)
        paths += sorted(known[index.parent].get(index.name, []))
    return paths


def _is_its_recording(folder, index):
    """Whether the raw data next to ``index`` is what this export was made from."""
    report = json.loads((folder / "sequence.json").read_bytes())
    return recording_name.index_hash(index) in (None, report.get("nativeIndexSha256"))


def _in_use(paths):
    """The first file that another program has open."""
    kernel = ctypes.WinDLL("kernel32", use_last_error=True)
    kernel.CreateFileW.restype = ctypes.c_void_p
    kernel.CreateFileW.argtypes = [wintypes.LPCWSTR, wintypes.DWORD, wintypes.DWORD, ctypes.c_void_p,
                                   wintypes.DWORD, wintypes.DWORD, ctypes.c_void_p]
    for path in paths:
        files = [Path(at) / name for at, _, names in os.walk(path) for name in names] if path.is_dir() else [path]
        for file in files:
            handle = kernel.CreateFileW(str(file), 0x80000000, 0, None, 3, 0, None)   # read, shared with nobody
            if handle in (None, ctypes.c_void_p(-1).value):
                if ctypes.get_last_error() == 32:   # sharing violation
                    return file
            else:
                kernel.CloseHandle(ctypes.c_void_p(handle))
    return None


def bin_problem(path, size):
    """Why the recycle bin of this drive would not keep ``size`` more bytes, or None."""
    import winreg
    root = Path(path).anchor
    kernel = ctypes.WinDLL("kernel32", use_last_error=True)
    if kernel.GetDriveTypeW(root) != 3:   # DRIVE_FIXED
        return f"{root} 没有回收站，请在资源管理器里自己删除"
    name = ctypes.create_unicode_buffer(64)
    if not kernel.GetVolumeNameForVolumeMountPointW(root, name, len(name)):
        return f"读不到 {root} 的回收站设置"
    volume = name.value[name.value.index("{"):name.value.index("}") + 1]
    base = r"Software\Microsoft\Windows\CurrentVersion\Explorer\BitBucket"
    try:
        with winreg.OpenKey(winreg.HKEY_CURRENT_USER, rf"{base}\Volume\{volume}") as key:
            capacity = winreg.QueryValueEx(key, "MaxCapacity")[0] << 20
            off = winreg.QueryValueEx(key, "NukeOnDelete")[0]
    except OSError:
        return f"读不到 {root} 的回收站设置，请先在资源管理器里往回收站删一个文件再试"
    if off:
        return f"{root} 的回收站设成了直接删除"

    class Info(ctypes.Structure):
        _fields_ = [("cbSize", wintypes.DWORD), ("size", ctypes.c_int64), ("count", ctypes.c_int64)]
    info = Info(ctypes.sizeof(Info))
    if ctypes.WinDLL("shell32").SHQueryRecycleBinW(ctypes.c_wchar_p(root), ctypes.byref(info)) != 0:
        return f"读不到 {root} 的回收站占用"
    # A full bin drops its oldest contents, which may be anything of the user's.
    if info.size + size > capacity:
        return f"{root} 的回收站放不下（还能放约 {max(0, capacity - info.size) / 1e9:.1f} GB），请先清空回收站"
    return None


def recycle(paths):
    """Move the paths into the recycle bin, together."""
    class Operation(ctypes.Structure):
        _fields_ = [("hwnd", wintypes.HWND), ("func", wintypes.UINT), ("source", ctypes.c_void_p),
                    ("target", ctypes.c_void_p), ("flags", ctypes.c_uint16), ("aborted", wintypes.BOOL),
                    ("names", ctypes.c_void_p), ("title", ctypes.c_void_p)]
    names = ctypes.create_unicode_buffer("\0".join(map(str, paths)) + "\0")   # and the buffer's own end
    # Silent, without questions or messages, undoable; asks before it would delete for good.
    operation = Operation(func=3, source=ctypes.cast(names, ctypes.c_void_p).value, flags=0x4 | 0x10 | 0x40 | 0x400 | 0x4000)
    code = ctypes.WinDLL("shell32").SHFileOperationW(ctypes.byref(operation))
    left = [path for path in paths if path.exists()]
    if code or operation.aborted or left:
        raise OSError(f"Windows 没有把它全部移到回收站（代码 {code}）" + (f"，还留着：{left[0]}" if left else ""))


def remove(rows, folders, callback=None, log=print):
    """Delete the takes in ``folders``; ``rows`` is a fresh scan. One that fails does not stop the rest."""
    known, by_folder = {}, {os.path.normcase(row["folder"]): row for row in rows}
    wanted = list(dict.fromkeys(os.path.normcase(str(folder)) for folder in folders))
    result, gone = {"schema": "vfx-recorder-removal-v1", "removed": 0, "bytes": 0, "failed": 0, "errors": []}, set()
    for done, key in enumerate(wanted, 1):
        row = by_folder.get(key)
        name = row["name"] if row else Path(key).name
        try:
            if row is None:
                raise ValueError("素材库里已经没有它")
            if row["interrupted"] or row["manifest"] != "ok":
                raise ValueError("上次补导出没有完成，请先处理")
            folder, index = Path(row["folder"]), row["index"]
            if os.lstat(folder).st_file_attributes & 0x400:   # a reparse point
                raise ValueError("它是一个链接，不是素材文件夹")
            if not _is_its_recording(folder, Path(index)):
                raise ValueError("原始数据和这条素材对不上")
            shared = any(other["index"] == index and other is not row and place not in gone for place, other in by_folder.items())
            paths = [folder] if shared else _paths(row, known)   # another export of the recording still needs it
            size = sum(size_of(path) for path in paths)
            if long := next((path for path in paths if len(str(path)) > MAX_PATH), None):
                raise ValueError(f"路径太长，放不进回收站：{long}")
            if used := _in_use(paths):
                raise ValueError(f"有文件正被其他程序使用：{used.name}")
            for root in {path.anchor for path in paths}:
                if problem := bin_problem(root, size):
                    raise ValueError(problem)
            recycle(paths)
        except (OSError, ValueError) as error:
            result["failed"] += 1
            if len(result["errors"]) < 5:
                result["errors"].append(f"{name}：{error}")
            log(f"  未删除 {name}：{error}")
        else:
            gone.add(key)
            result["removed"] += 1
            result["bytes"] += size
            if row["group"]:
                try:
                    folder.parent.rmdir()   # only when nothing is left in the group
                except OSError:
                    pass
        if callback:
            callback("remove", done, len(wanted))
    return result
