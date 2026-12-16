"""Names and places of exported recordings (0.8.0, S9).

Raw recordings keep their native names (draws-PID-START-shot-N.json): the add-on,
the archives and every hash refer to them. The plugin writes what was recorded
next to the index before recording starts (<index>.label.json), and the export
goes into a library:

    capture folder/
        draws-....json, .fanpack, .label.json
        素材库/<group>/<name>/sequence.json, 03-video/<name>_multiply.mp4, ...

An export finds its raw data by file name in the folders above it, so a group or
an export folder can be renamed by hand. Exports made before S9 lie next to the
index and keep their fixed file names.
"""
import hashlib
import json
from pathlib import Path

LIBRARY = "素材库"
LABEL_SCHEMA = "recording-label/1"
LABEL_SUFFIX = ".label.json"
PREVIEW_SUFFIX = "_预览.png"
MAX_NAME = 80
_FORBIDDEN = set('<>:"/\\|?*%')   # % too: ExtendScript's File() reads %XX as an escape
DEPTH = 3                          # folders between the capture folder and an export


def valid_name(name):
    """A single plain file name part; the plugin builds it, nothing here repairs it."""
    return isinstance(name, str) and 0 < len(name) <= MAX_NAME and name == name.strip(" .") and \
        name.isprintable() and not any(c in _FORBIDDEN for c in name)


def label_path(index):
    return index.with_name(index.name + LABEL_SUFFIX)


def read_label(index, request_token=None):
    """The label of a recording, or None: a missing or foreign one never stops an export."""
    try:
        label = json.loads(label_path(Path(index)).read_bytes())
    except (OSError, ValueError):
        return None
    if not isinstance(label, dict) or label.get("schema") != LABEL_SCHEMA or not valid_name(label.get("name")) or \
            request_token is not None and label.get("requestToken") != request_token:
        return None
    return label


def media_name(report):
    """The prefix of an export's media files; None for exports with the fixed names."""
    name = report.get("mediaName")
    return name if valid_name(name) else None


def find_index(folder, report):
    """The raw index of an export: in the nearest folder above it that has the file or its leftovers.

    When several folders have one of that name, the one this export was made from (S9b).
    """
    name = report.get("nativeIndexFile", report.get("nativeIndex", ""))
    if not isinstance(name, str) or not name or Path(name).name != name:
        return folder.parent / "missing-index"
    found = [parent / name for parent in list(folder.parents)[:DEPTH]
             if (parent / name).is_file() or (parent / (name + ".raw-deleted.json")).is_file()]
    if len(found) > 1:
        wanted = report.get("nativeIndexSha256")
        found = [path for path in found if wanted and _index_hash(path) == wanted] or found
    return found[0] if found else folder.parent / name


def _index_hash(index):
    try:
        if index.is_file():
            return hashlib.sha256(index.read_bytes()).hexdigest()
        return json.loads(index.with_name(index.name + ".raw-deleted.json").read_bytes()).get("indexSha256")
    except (OSError, ValueError, AttributeError):
        return None


def export_containers(capture_folder):
    """The folders that may hold exports: the capture folder, the library and its groups."""
    capture_folder = Path(capture_folder)
    yield capture_folder
    library = capture_folder / LIBRARY
    if not library.is_dir():
        return
    yield library
    for group in sorted(library.iterdir()):
        if group.is_dir() and not group.name.startswith(".") and not (group / "sequence.json").is_file():
            yield group
