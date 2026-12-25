"""Deleting takes: the export and everything its recording left, into the recycle bin (0.8.0).

Afterwards it is as if the take had never been recorded. Only what a scan of the library lists
can be deleted, and of the raw data only what the recorder itself wrote into the capture folder.
Nothing is deleted for good: what the recycle bin does not take stays where it is.
"""
import ctypes
from ctypes import wintypes
import json
import os
from pathlib import Path
import re

import raw_pack
import recording_name
import space

MAX_PATH = 259   # the shell takes no longer ones
# What the add-on, the plugin and these tools write next to a recording, after the name of its index.
OWN = re.compile(r"(|\.(arm|closed|fanpack|(ready|recording|waiting|trigger|label|shot|raw-deleted|progress)\.json)"
                 r"|\.swapchain\.[a-z0-9]+|\.frame-\d+\.(fanop|fanref|fanstage|json(\.rt0tiles)?)"
                 r"|\.draw-\d+\.((before|after)\.[a-z0-9]+|post\.d24s8|((stencil|conditional)\.)?packet))"
                 r"(\.(tmp|partial|part\.\d+))?")
OWN_REVIEW = re.compile(r"review(-[a-z0-9-]+)?\.(json|png)")


def leftovers(folder):
    """{index name: [paths]} of what recordings left in a capture folder: index, frames, notes, reviews.

    A file of the user's own is not among them, whatever its name begins with."""
    found, reviews = {}, []
    for entry in list(os.scandir(folder)):
        match = space.CAPTURE.fullmatch(entry.name)
        if match and OWN.fullmatch(match["rest"]) and entry.is_file(follow_symlinks=False):
            found.setdefault(match["report"], []).append(Path(entry.path))
        elif entry.name.endswith("-review") and entry.is_dir(follow_symlinks=False):
            reviews.append(entry)
    for entry in reviews:
        report = entry.name.removesuffix("-review") + ".json"
        if report in found:
            inside = list(os.scandir(entry.path))
            own = [Path(at.path) for at in inside if OWN_REVIEW.fullmatch(at.name) and at.is_file(follow_symlinks=False)]
            found[report] += own if len(own) < len(inside) else [Path(entry.path)]
    return found


def size_of(path):
    path = Path(path)
    if not path.is_dir():
        return path.stat().st_size
    return sum((Path(at) / name).stat().st_size for at, _, names in os.walk(path) for name in names)


def add_sizes(rows, captures):
    """What deleting each row of a scan would move away, in bytes."""
    try:
        raw = leftovers(captures)
    except OSError:
        raw = {}
    for row in rows:
        try:
            folder = Path(row["folder"])
            row["bytes"] = sum(size_of(path) for path in [*([folder] if folder.is_dir() else []), *raw.get(_index_name(row), [])])
        except OSError:
            row["bytes"] = 0


def _index_name(row):
    return Path(row["index"]).name


def _check(folder, token, index, raw):
    """That ``folder`` still holds the take that was chosen, only that, and that ``raw`` is what it was made from."""
    report = json.loads((folder / "sequence.json").read_bytes())
    if report.get("requestToken") != token:
        raise ValueError("这个文件夹里现在是另一条录制，请刷新后重新选择")
    for at, _, names in os.walk(folder):
        if Path(at) != folder and "sequence.json" in names:
            raise ValueError(f"它里面还有别的录制，请先移出来：{Path(at).name}")
    if raw and recording_name.index_hash(index) != report.get("nativeIndexSha256"):
        raise ValueError(f"原始数据和这条素材对不上，请在资源管理器里处理：{index.name}")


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


def remove(rows, takes, captures, callback=None, log=print):
    """Delete ``takes``: the folder of each and the token it had when it was listed; ``rows`` is a fresh scan.

    One that fails does not stop the rest.
    """
    by_folder = {os.path.normcase(row["folder"]): row for row in rows}
    wanted = {os.path.normcase(take["folder"]): take["token"] for take in takes}
    result, gone = {"schema": "vfx-recorder-removal-v1", "removed": 0, "bytes": 0, "failed": 0, "errors": []}, set()
    for done, key in enumerate(wanted, 1):
        row = by_folder.get(key)
        name = row["name"] if row else Path(key).name
        try:
            if row is None:
                raise ValueError("素材库里已经没有它")
            if row["interrupted"] or row["manifest"] != "ok":
                raise ValueError("上次补导出没有完成，请先处理")
            folder, index = Path(row["folder"]), Path(captures) / _index_name(row)
            if os.lstat(folder).st_file_attributes & 0x400:   # a reparse point
                raise ValueError("它是一个链接，不是素材文件夹")
            shared = any(_index_name(other) == index.name and other is not row and place not in gone for place, other in by_folder.items())
            # Neither packed nor exported again by another program meanwhile.
            with raw_pack.exclusive(folder.with_name(f".{folder.name}.reexport.lock"), "这条素材"), \
                    raw_pack.exclusive(index.with_name(index.name + ".raw-lock"), "这次录制的原始数据"):
                try:
                    raw = sorted(leftovers(captures).get(index.name, []))
                except OSError as error:
                    raise ValueError(f"读不到采集目录里的原始数据：{error}") from None
                _check(folder, wanted[key], index, raw)
                paths = [folder] if shared else [folder, *raw]   # another export of the recording still needs it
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
