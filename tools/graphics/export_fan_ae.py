"""Turn a completed native blue fan capture into an editable After Effects sequence."""
import argparse
import atexit
import hashlib
import json
import os
from pathlib import Path
import re
import shutil
import sys
import tempfile
import time

from fan_display_profile import InsufficientColorEvidence, resolve_profile
from pack_fan_sequence import pack, read_index
from pack_fan_operations import move_with_retry, write_manifest
import export_integrity
import raw_pack
import recording_name
import take_removal
import video_layers


PACED_EXPORT_SCHEMA = "fan-paced-operation-export-v2"
GENERIC_EXPORT_SCHEMA = "generic-paced-operation-export-v1"
GENERIC_NATIVE_SCHEMA = "generic-native-operation-sequence-v1"
GENERIC_IMPORTER = "导入通用特效序列.jsx"
PLUGIN_IMPORTER = "导入蓝扇序列.jsx"


def export(index, output, replayer, adapter_index=None):
    index = index.resolve(strict=True)
    output = output.resolve()
    if output.exists():
        raise FileExistsError(f"输出目录已存在，请选择新目录。{output}")
    replayer = replayer.resolve(strict=True)
    capture, source_hash = read_index(index, allow_verified_prefix=True)
    profile = resolve_profile(index, capture)
    if profile["evidenceSha256"].get(index.name) != source_hash:
        raise ValueError("采集记录在测量颜色期间发生变化。")
    output.parent.mkdir(parents=True, exist_ok=True)
    with tempfile.TemporaryDirectory(dir=output.parent, prefix=".fan-export-") as work:
        staged = Path(work) / "sequence"
        def render(adapter):
            return pack(index, staged, profile["slope"], profile["offset"],
                        require_measured_backing=True, alpha_witness_replay_exe=replayer,
                        allow_verified_prefix=True, color_mode="portable", replay_adapter_index=adapter,
                        prepare_ae_project=True, auto_cycle=True)

        try:
            result = render(adapter_index)
        except ValueError as error:
            if adapter_index is not None or "captured_adapter_unavailable" not in str(error):
                raise
            # Windows can issue a new LUID after a restart. The native replayer still
            # requires a byte-exact original RGBA result for every substituted draw.
            result = render(0)
            result["replayAdapterFallback"] = "Captured adapter LUID unavailable; used DXGI adapter 0 with per-draw original-byte verification."
        if result["nativeIndexSha256"] != source_hash:
            raise ValueError("采集记录在导出期间发生变化。")
        # The calibration and the selected output must describe the same raw pixel reads.
        sampled = profile["evidenceSha256"]
        for frame in result["frames"]:
            if any(sampled[key] != sha for key, sha in frame["inputSha256"].items() if key in sampled):
                raise ValueError("颜色取样与导出读取的原始帧已不一致。")
        result["displayProfile"] = profile
        (staged / "sequence.json").write_text(json.dumps(result, indent=2, allow_nan=False) + "\n", encoding="utf-8")
        if output.exists():
            raise FileExistsError(output)
        move_with_retry(staged, output)
    return result


class ProgressFile:
    """Atomically publish {"phase","done","total"} for the plugin to poll."""

    def __init__(self, path):
        self.path, self.last = (Path(path) if path else None), 0.0

    def __call__(self, phase, done, total, force=False):
        if self.path is None:
            return
        now = time.monotonic()
        if not force and done != total and now - self.last < 0.2:
            return
        self.last = now
        temp = self.path.with_name(self.path.name + ".tmp")
        # 0.6.1: progress is cosmetic. The plugin may hold the file open while
        # it polls (Windows then refuses the replace with WinError 5); never let
        # that abort an export or a raw-data archive. Skip this update instead.
        try:
            temp.write_text(json.dumps({"phase": phase, "done": done, "total": total}), encoding="utf-8")
            os.replace(temp, self.path)
        except OSError:
            pass

    def close(self):
        for path in (self.path, self.path and self.path.with_name(self.path.name + ".tmp")):
            if path is None:
                continue
            try:
                path.unlink()
            except OSError:
                pass


def resolve_video(formats, ffmpeg_path):
    """Return (formats, ffmpeg, note). Without ffmpeg, videos are skipped and EXR is kept or added."""
    videos = [f for f in formats if f in video_layers.VIDEO_FORMATS]
    if not videos:
        return formats, None, None
    ffmpeg, detail = video_layers.find_ffmpeg(ffmpeg_path)
    if ffmpeg is not None:
        return formats, ffmpeg, None
    kept = [f for f in formats if f not in videos] or ["exr"]
    return kept, None, f"未导出视频：{detail}" + ("已改为导出 EXR。" if "exr" not in formats else "")


def export_paced(index, output, first=None, last=None, approved_review=None,
                 precision="half", crop=False, coverage=False, progress=None, raw_action=None,
                 formats=("exr",), ffmpeg_path=None, preview=False):
    from pack_fan_operations import export as export_operations, preview_files
    from operation_review import verify_review

    index = index.resolve(strict=True)
    output = output.resolve()
    if output.exists():
        raise FileExistsError(f"输出目录已存在，请选择新目录。{output}")
    source = index.read_bytes()
    capture = json.loads(source)
    if capture.get("samplingMode") != "paced_qpc":
        raise ValueError("此整理模式需要原始 60 帧全画幅蓝扇录制。")
    if capture.get("schema") != GENERIC_NATIVE_SCHEMA:
        formats = ["exr"]  # blue-fan exports keep their 0.6 EXR layout
    formats, ffmpeg, video_note = resolve_video(list(formats), ffmpeg_path)
    generic = capture.get("schema") == GENERIC_NATIVE_SCHEMA
    label = recording_name.read_label(index, capture.get("requestToken")) if generic else None
    output.parent.mkdir(parents=True, exist_ok=True)
    with tempfile.TemporaryDirectory(dir=output.parent, prefix=".fan-export-") as work:
        staged = Path(work) / "sequence"
        result = export_operations(index, staged, fps=60, whole_cycle=not capture.get("manualStopMode", False),
                                   first=first, last=last, precision=precision, crop=crop, coverage=coverage,
                                   progress=progress, formats=formats, ffmpeg=ffmpeg,
                                   name=label["name"] if label else None, label=label, find_brightest=generic and preview)
        if video_note:
            result["videoSkipped"] = video_note
        if result["nativeIndexSha256"] != hashlib.sha256(source).hexdigest():
            raise ValueError("采集记录在导出期间发生变化。")
        verify_review(approved_review, result["nativeIndexSha256"], result["sourceFrames"])
        importer = "导入全屏蓝扇.jsx"
        if generic:
            # The generic exporter already names its own importer.
            plugin_importer = "导入通用特效序列.jsx"
        else:
            plugin_importer = PLUGIN_IMPORTER
            (staged / importer).rename(staged / PLUGIN_IMPORTER)
            guide = staged / "导入说明.txt"
            guide.write_text(guide.read_text(encoding="utf-8-sig").replace(importer, PLUGIN_IMPORTER), encoding="utf-8-sig")
        result.update(schema=GENERIC_EXPORT_SCHEMA if generic else PACED_EXPORT_SCHEMA,
                      hostExecutable=capture["hostExecutable"],
                      processId=capture["processId"], sessionShot=capture["sessionShot"],
                      requestToken=capture["requestToken"], nativeIndexFile=index.name, importer=plugin_importer)
        if generic and preview:
            # Before the raw data may be deleted below. The layers are what was asked for:
            # a preview that cannot be made is reported and nothing else.
            import still_export
            if progress:
                progress("preview", 0, 1)
            try:
                if "brightestFrame" not in result:
                    raise ValueError(result.pop("brightestSkipped", "录制里没有可见的特效。"))
                result["preview"] = still_export.write_preview(index, result["brightestFrame"], staged,
                                                               recording_name.media_name(result))
                guide = preview_files(result, result["previewSourceTimes"], plugin_importer)["导入说明.txt"]
                (staged / "导入说明.txt").write_bytes(guide)
            except (MemoryError, OSError, RuntimeError, ValueError) as error:
                # Either a preview with its entry and guide, or none of them (S9b).
                if entry := result.pop("preview", None):
                    (staged / entry["file"]).unlink(missing_ok=True)
                result["previewSkipped"] = f"未生成预览图。{error}"
        if generic:
            # M1: how it was shot, in metres. Costs nothing but itself when it cannot be made.
            import shot_record
            try:
                if shot := shot_record.build(index, capture, result):
                    shot_record.write(staged, shot)
                    result["shot"] = {"file": shot_record.FILE, "summary": shot["summary"]}
            except (ArithmeticError, AttributeError, KeyError, IndexError, OSError, TypeError, ValueError) as error:
                result["shotSkipped"] = f"未生成拍摄记录。{type(error).__name__} {error}"
        (staged / "sequence.json").write_text(json.dumps(result, indent=2, allow_nan=False) + "\n", encoding="utf-8")
        move_with_retry(staged, output)
    if raw_action:
        # The export is complete and kept even if archiving the raw data fails;
        # raw_pack never deletes an original before its archive is verified.
        try:
            if raw_action == "pack":
                result["rawArchive"] = raw_pack.pack(index, progress)
            elif raw_action == "delete":
                require_complete(output, result, formats, ffmpeg)
                result["rawArchive"] = {"deleted": True, **raw_pack.delete_raw(index, result["nativeIndexSha256"])}
        except (OSError, ValueError) as error:
            result["rawArchive"] = {"action": raw_action, "error": str(error)}
        write_manifest(output, result)
    return result


def require_complete(folder, report, formats, ffmpeg):
    """Read an export back in full: once its raw data is gone it cannot be made again."""
    json.loads((folder / "sequence.json").read_bytes())
    for fmt in formats:
        state, detail = export_integrity.check(folder, report, fmt, full=True, ffmpeg=ffmpeg)
        if state != "verified":
            raise ValueError(f"导出的文件没有通过核对，原始数据都留着：{detail or '文件不见了'}")


def format_paths(fmt, report):
    return ("01-multiply", "02-add") if fmt == "exr" else \
        tuple(video_layers.video_paths(fmt, recording_name.media_name(report)).values())


def present_formats(folder, report):
    """Formats whose files pass the light integrity check (0.7.1: names, headers, box structure, sizes)."""
    return [fmt for fmt, row in export_integrity.check_all(folder, report).items() if row["state"] in ("found", "verified")]


def _expected(report, fmt):
    return export_integrity.expected_files(fmt, len(report["sourceFrames"]), recording_name.media_name(report))


def occupied_formats(folder, report, formats):
    """Formats with at least one of their own files on disk, whole or not (S9b).

    A damaged file may be one the user edited, so replacing it needs the same
    confirmation as replacing a complete one.
    """
    return [fmt for fmt in formats if any(os.path.lexists(folder / rel) for rel in _expected(report, fmt))]


def keep_other_files(folder, staged, report, formats):
    """Copy whatever else lies in the layer folders into the staged ones, which replace them whole (S9b)."""
    if "exr" not in formats:
        return []   # videos are replaced file by file
    own, kept = {os.path.normcase(rel) for rel in _expected(report, "exr")}, []   # Windows does not tell letter case apart
    for layer in format_paths("exr", report):
        for path in sorted((folder / layer).rglob("*")) if (folder / layer).is_dir() else []:
            rel = path.relative_to(folder).as_posix()
            if path.is_dir():
                (staged / rel).mkdir(parents=True, exist_ok=True)
            elif os.path.normcase(rel) not in own:
                (staged / rel).parent.mkdir(parents=True, exist_ok=True)
                shutil.copy2(path, staged / rel)
                if export_integrity.sha256_file(path) != export_integrity.sha256_file(staged / rel):
                    raise OSError(f"无法完整保留目录里的其他文件：{rel}")
                kept.append(rel)
    return kept


BACKUP_PREFIX = ".fan-reexport-backup-"
BACKUP_NAME = re.compile(re.escape(BACKUP_PREFIX) + r"(?P<folder>.+)-\d{8}-\d{6}-\d+")


class RollbackFailed(RuntimeError):
    """A re-export failed and the old files could not all be put back; they are kept in .backup."""

    def __init__(self, message, backup):
        super().__init__(message)
        self.backup = backup


class PendingRecovery(RuntimeError):
    """0.7.1: an earlier re-export of this folder left a backup that still has to be dealt with."""

    def __init__(self, message, backup):
        super().__init__(message)
        self.backup = backup


def _digests(folder, rels):
    """{relative POSIX path: sha256} of every file at or under the given relative paths."""
    out = {}
    for rel in rels:
        path = folder / rel
        files = sorted(p for p in path.rglob("*") if p.is_file()) if path.is_dir() else [path] if path.is_file() else []
        for f in files:
            out[f.relative_to(folder).as_posix()] = export_integrity.sha256_file(f)
    return out


def _write_journal(backup, journal):
    temp = backup / "journal.json.tmp"
    temp.write_text(json.dumps(journal, ensure_ascii=False, indent=2), encoding="utf-8")
    os.replace(temp, backup / "journal.json")


def replace_items(folder, staged, items, required=(), keep=None):
    """Replace folder/<item> by staged/<item> for every item, all or nothing (0.7.1).

    Old items are moved into a backup folder next to the export (not a
    temporary folder: it must survive a failed rollback). A journal records
    every step. On failure the new items are removed and the old ones moved
    back, and the result is compared with the SHA-256 taken before; if that
    is impossible the backup stays and RollbackFailed names it.
    R9f: nothing is touched unless every item, and every file in ``required``, is
    staged. ``keep(backup)`` may add to the staged items once the old ones have moved.
    Returns the backup path if it could not be removed after success, else None.
    """
    if missing := [rel for rel in (*items, *required) if not (staged / rel).exists()]:
        raise FileNotFoundError(f"新生成的文件不见了，可能被安全软件隔离：{missing[0]}")
    if strange := [rel for rel in items if os.path.lexists(folder / rel) and (folder / rel).is_dir() != (staged / rel).is_dir()]:
        raise FileExistsError(f"目录里的「{strange[0]}」不是导出生成的，没有改动任何文件。请先把它移走或改名。")
    sizes = {rel: (staged / rel).stat().st_size for rel in (*items, *required) if (staged / rel).is_file()}
    backup = folder.parent / f"{BACKUP_PREFIX}{folder.name}-{time.strftime('%Y%m%d-%H%M%S')}-{os.getpid()}"
    backup.mkdir()
    journal = {"schema": "reexport-journal/1", "folder": folder.name, "items": list(items),
               "before": _digests(folder, items), "backedUp": [], "installed": [], "state": "replacing"}
    try:
        _write_journal(backup, journal)
    except BaseException:
        shutil.rmtree(backup, ignore_errors=True)  # nothing has been moved yet
        raise
    try:
        for rel in items:
            if (folder / rel).exists():
                (backup / rel).parent.mkdir(parents=True, exist_ok=True)
                move_with_retry(folder / rel, backup / rel)
                journal["backedUp"].append(rel)
                _write_journal(backup, journal)
        if keep:
            keep(backup)
        for rel in items:
            (folder / rel).parent.mkdir(parents=True, exist_ok=True)
            move_with_retry(staged / rel, folder / rel)
            journal["installed"].append(rel)
            _write_journal(backup, journal)
        if gone := [rel for rel, size in sizes.items() if not (folder / rel).is_file() or (folder / rel).stat().st_size != size]:
            raise FileNotFoundError(f"换上的新文件不见了或不完整，可能被安全软件隔离：{gone[0]}")
        # R1: the commit mark is part of the transaction. If it cannot be
        # written, the new files are taken out again and the old ones restored,
        # so a reported failure always means "nothing changed".
        journal["state"] = "committed"
        _write_journal(backup, journal)
    except BaseException as exc:
        try:
            discard = backup / ".failed-new"
            for rel in reversed(journal["installed"]):
                (discard / rel).parent.mkdir(parents=True, exist_ok=True)
                move_with_retry(folder / rel, discard / rel)
            for rel in reversed(journal["backedUp"]):
                (folder / rel).parent.mkdir(parents=True, exist_ok=True)
                move_with_retry(backup / rel, folder / rel)
            if _digests(folder, items) != journal["before"]:
                raise RuntimeError("恢复后的文件与补导出前的摘要不一致。")
        except BaseException as failure:
            journal.update(state="rollback-failed", error=f"{type(exc).__name__}: {exc}",
                           rollbackError=f"{type(failure).__name__}: {failure}")
            try:
                _write_journal(backup, journal)
            except OSError:
                pass
            raise RollbackFailed(f"补导出失败，自动恢复也没有完成。原来的素材保存在：{backup}"
                                 f"（journal.json 记录了每一步）。原因：{exc}；恢复时：{failure}", backup) from exc
        journal["state"] = "rolled-back"
        try:
            _write_journal(backup, journal)
        except OSError:
            pass
        shutil.rmtree(backup, ignore_errors=True)
        raise
    try:
        shutil.rmtree(backup)
    except OSError:
        return backup
    return None


FINISHED_JOURNAL_STATES = ("committed", "rolled-back")


def interrupted_reexports(capture_folder):
    """{export folder name: [backup paths, newest first]} for re-exports that did not finish cleanly.

    A journal still "replacing" means the process stopped mid-way (or, before
    R1, that the commit mark could not be written); "rollback-failed" means the
    automatic restore did not finish. Several backups of one folder are merged.
    """
    found = {}
    for child in Path(capture_folder).iterdir():
        if not (child.is_dir() and child.name.startswith(BACKUP_PREFIX)):
            continue
        try:
            journal = json.loads((child / "journal.json").read_bytes())
            name, state = journal.get("folder"), journal.get("state")
            if not isinstance(name, str) and state not in FINISHED_JOURNAL_STATES:
                raise ValueError("no folder")
        except (OSError, ValueError, AttributeError):
            # R9f: the old layers may be in there, so it counts. The folder's own name says what of.
            match = BACKUP_NAME.fullmatch(child.name)
            name, state = match and match["folder"], "unreadable"
        # Only a plain folder name next to the backup counts (no separators or "..").
        if not isinstance(name, str) or not name or name in (".", "..") or Path(name).name != name or "\\" in name:
            continue
        if state in FINISHED_JOURNAL_STATES:
            continue
        found.setdefault(name, []).append((child.stat().st_mtime, str(child)))
    return {name: [path for _, path in sorted(rows, reverse=True)] for name, rows in found.items()}


def pending_recovery_text(backups):
    more = f"（另有 {len(backups) - 1} 个较早的备份目录）" if len(backups) > 1 else ""
    return (f"上次补导出没有完成，原来的素材保存在：{backups[0]}{more}。"
            "请先把备份中的文件放回导出目录，或确认不再需要，再删除备份目录；之后才能再次补导出。")


def raw_status(index):
    deleted = raw_pack.deleted_marker(index).exists()
    if not index.is_file():
        return "deleted" if deleted else "missing"
    if raw_pack.pack_path(index).exists():
        return "packed"
    # R9f: what is on disk counts; a deletion that stopped before its first file left everything.
    capture = json.loads(index.read_bytes())
    frames = capture.get("frames") or []
    if frames and all((index.parent / f["file"]).is_file() for f in frames):
        return "raw"
    return "deleted" if deleted else "incomplete"


def read_generic_export(folder):
    report = json.loads((folder / "sequence.json").read_bytes())
    if not isinstance(report, dict) or report.get("schema") != GENERIC_EXPORT_SCHEMA or report.get("importer") != GENERIC_IMPORTER:
        raise ValueError("这不是通用录制的导出目录。")
    return report


def scan_exports(folder, library=None):
    """List generic exports in a capture folder with their formats and raw-data state (0.7).

    0.7.1: "formats" lists only formats passing the light integrity check;
    "formatStates" gives found / verified / damaged / missing with a reason;
    "interrupted" names the backup of a re-export whose rollback did not finish.
    """
    rows = []
    for container, group in recording_name.export_containers(folder, library):   # S9: also the library and its groups
        rows += _scan_container(container, group, folder)
    take_removal.add_sizes(rows, folder)
    rows.sort(key=lambda row: row["modified"], reverse=True)
    return {"exports": rows}


def _shown(child, report):
    """S10: what the library page shows besides the state: the picture, the length, when."""
    preview = report.get("preview")
    picture = child / preview["file"] if isinstance(preview, dict) and isinstance(preview.get("file"), str) and \
        Path(preview["file"]).name == preview["file"] else None
    timeline, fps = report.get("timelineSourceIndices"), report.get("outputFps")
    seconds = round(len(timeline) / fps, 2) if isinstance(timeline, list) and isinstance(fps, (int, float)) and fps > 0 else None
    label = report.get("label") if isinstance(report.get("label"), dict) else {}
    preset = label.get("preset") if isinstance(label.get("preset"), dict) else {}
    shot = report.get("shot")
    return {"preview": str(picture) if picture and picture.is_file() else None, "seconds": seconds,
            "recordedAt": label.get("recordedAt") if isinstance(label.get("recordedAt"), str) else None,
            "presetName": preset.get("name") if isinstance(preset.get("name"), str) else None,
            "effect": preset.get("path") if isinstance(preset.get("path"), str) else None,
            "shot": shot["summary"] if isinstance(shot, dict) and isinstance(shot.get("summary"), str) else None}


def _export_row(child, group, captures, backups):
    report = read_generic_export(child)
    index = recording_name.find_index(child, report, captures)
    try:
        status = raw_status(index)
    except (AttributeError, KeyError, OSError, TypeError, ValueError):
        status = "incomplete"
    try:
        states = export_integrity.check_all(child, report)
    except OSError as exc:
        states = {fmt: {"state": "damaged", "detail": f"无法读取：{exc}"} for fmt in video_layers.ALL_FORMATS}
    return {"folder": str(child), "name": child.name, "index": str(index),
            "frames": len(report.get("sourceFrames", [])),
            "formats": [f for f, r in states.items() if r["state"] in ("found", "verified")],
            "formatStates": states, "interrupted": (backups or [None])[0],
            "interruptedBackups": backups, "manifest": "ok",
            "token": report.get("requestToken"), "raw": status, "modified": int((child / "sequence.json").stat().st_mtime),
            "group": group, **_shown(child, report)}


def _scan_container(folder, group, captures):
    rows = []
    pending = interrupted_reexports(folder)
    listed = set()
    for child in sorted(Path(folder).iterdir()):
        if not child.is_dir() or child.name.startswith("."):
            continue
        try:
            row = _export_row(child, group, captures, pending.get(child.name, []))
        except (AttributeError, KeyError, OSError, TypeError, ValueError):   # one broken manifest does not hide the others
            row = None
        if row is None:
            # R2: a pending recovery is listed even when its manifest is gone or unreadable.
            if child.name in pending:
                problem = "missing" if not (child / "sequence.json").is_file() else "unreadable"
                rows.append({**pending_row(folder, child.name, pending[child.name], problem), "group": group})
                listed.add(child.name)
            continue
        rows.append(row)
        listed.add(child.name)
    for name, backups in pending.items():
        if name not in listed:  # the export folder itself is gone
            rows.append({**pending_row(folder, name, backups, "folder-missing"), "group": group})
    return rows


def pending_row(capture_folder, name, backups, problem):
    """R2: a scan row built from the re-export journal alone; frames and formats are unknown."""
    try:
        modified = int(Path(backups[0]).stat().st_mtime)
    except OSError:
        modified = 0
    return {"folder": str(Path(capture_folder) / name), "name": name, "index": "", "frames": None,
            "formats": [], "formatStates": {}, "interrupted": backups[0], "interruptedBackups": backups,
            "manifest": problem, "token": None, "raw": "unknown", "modified": modified, "next": pending_recovery_text(backups)}


def verify_export(folder, ffmpeg_path=None):
    """0.7.1: full integrity check of one generic export (SHA-256, or decoding for older exports)."""
    folder = Path(folder).resolve(strict=True)
    report = read_generic_export(folder)
    ffmpeg, _ = video_layers.find_ffmpeg(ffmpeg_path)
    return {"folder": str(folder), "formatStates": export_integrity.check_all(folder, report, full=True, ffmpeg=ffmpeg)}


def add_formats(index, folder, formats, **options):
    """Export more formats from the raw data of an earlier generic recording into its folder (0.7).

    R9f: one at a time for each folder, also between programs.
    """
    folder = folder.resolve(strict=True)
    with raw_pack.exclusive(folder.with_name(f".{folder.name}.reexport.lock"), "这个导出目录"):
        return _add_formats(index, folder, formats, **options)


def _add_formats(index, folder, formats, *, precision="half", ffmpeg_path=None, overwrite=False, progress=None):
    from pack_fan_operations import export as export_operations, preview_files, sha256_file

    index = index.resolve(strict=True)
    backups = interrupted_reexports(folder.parent).get(folder.name)
    if backups:
        raise PendingRecovery(pending_recovery_text(backups), backups[0])
    report = read_generic_export(folder)
    if report.get("nativeIndexSha256") != sha256_file(index):
        raise ValueError("原始录制记录与导出目录不符。")
    status = raw_status(index)
    if status not in ("raw", "packed"):
        raise ValueError({"deleted": "这次录制的原始数据已删除，无法重新导出。",
                          "missing": "找不到这次录制的原始记录。"}.get(status, "这次录制的原始数据不完整，无法重新导出。"))
    asked = video_layers.parse_formats(",".join(formats))
    wanted, ffmpeg, note = resolve_video(asked, ffmpeg_path)

    def refuse_silent_overwrite(names):
        if overwrite:
            return
        if existing := occupied_formats(folder, report, names):
            whole = present_formats(folder, report)
            shown = {"exr": "EXR 序列", **{f: v["label"] for f, v in video_layers.VIDEO_FORMATS.items()}}
            raise FileExistsError("已有文件：" + "、".join(shown[f] + ("" if f in whole else "（不完整或改动过）") for f in existing) +
                                  "。确认后会重新生成并替换它们，目录里的其他文件会保留。")

    def refuse_substitute():
        # R9f: leave to replace the asked formats never covers the EXR made instead of a video.
        if occupied_formats(folder, report, [f for f in wanted if f not in asked]):
            raise ValueError(f"{video_layers.find_ffmpeg(ffmpeg_path)[1]}目录里已有 EXR 序列，没有改动任何文件。")

    refuse_silent_overwrite(asked)
    refuse_substitute()
    if note and not overwrite and occupied_formats(folder, report, wanted):
        raise ValueError(note)
    first, last = report["sourceRangeInclusive"]
    with tempfile.TemporaryDirectory(dir=folder.parent, prefix=".fan-reexport-") as work:
        work = Path(work)
        result = export_operations(index, work / "new", fps=report["outputFps"], whole_cycle=False,
                                   first=first, last=last, precision=precision, crop=False, coverage=False,
                                   progress=progress, formats=wanted, ffmpeg=ffmpeg,
                                   name=recording_name.media_name(report))
        if [f["sha256"] for f in result["sourceFrames"]] != [f["sha256"] for f in report["sourceFrames"]] or \
                result["timelineSourceIndices"] != report["timelineSourceIndices"]:
            raise ValueError("重新读取的原始帧与原导出不一致，未做任何修改。")
        # The export took a while: build on the manifest and the files as they are now (S9b).
        before, report = report, read_generic_export(folder)
        if any(report.get(key) != before.get(key) for key in ("nativeIndexSha256", "mediaName", "sourceFrames")):
            raise ValueError("导出目录在补导出期间变成了另一条录制，未做任何修改。")
        refuse_silent_overwrite(wanted)
        refuse_substitute()
        present = present_formats(folder, report)
        merged = dict(report)
        formats_now = [f for f in video_layers.ALL_FORMATS if f in set(present) | set(wanted)]
        merged.update(formats=formats_now, previewSourceTimes=result["previewSourceTimes"])
        if "exr" in wanted:
            merged.update(exrPrecision=result["exrPrecision"], exrCrop=False, dataWindows=result["dataWindows"])
        elif "exr" not in formats_now:
            merged.update(exrPrecision=None, dataWindows=None)
        if result.get("video"):
            merged["video"] = {**(report.get("video") or {}), **result["video"]}
            merged.update(videoClippedPixels=result["videoClippedPixels"], ffmpeg=result["ffmpeg"])
        merged["integrity"] = export_integrity.merge(report.get("integrity"), result.get("integrity"), wanted,
                                                     len(report["sourceFrames"]), recording_name.media_name(report))
        history = list(report.get("reexports", []))
        history.append({"formats": wanted, "overwrite": overwrite, "time": time.strftime("%Y-%m-%d %H:%M:%S"),
                        "exportSeconds": result["performance"]["exportSeconds"]})
        merged["reexports"] = history
        if note:
            merged["videoSkipped"] = note
        # 0.7.1: the manifest, importer and guide are staged next to the new
        # layers and replaced together with them, all or nothing.
        staged = work / "new"
        names = list(preview_files(merged, result["previewSourceTimes"], GENERIC_IMPORTER).items())
        for name, data in names:
            (staged / name).parent.mkdir(parents=True, exist_ok=True)
            (staged / name).write_bytes(data)
        keep_other_files(folder, staged, report, wanted)
        layers = [rel for fmt in wanted for rel in format_paths(fmt, report)]
        items = layers + [name for name, _ in names if name not in layers]
        required = [rel for fmt in wanted for rel in _expected(report, fmt)]
        # What was saved into a layer folder since the copy above is still taken along.
        leftover = replace_items(folder, staged, items, required, lambda old: keep_other_files(old, staged, report, wanted))
        if leftover:
            note = (note + " " if note else "") + f"补导出已完成，但备份目录未能删除，可手动删除：{leftover}"
    return {"folder": str(folder), "added": wanted, "formats": formats_now, "note": note}


def main():
    # The plugin reads bounded UTF-8 diagnostics from the child process.
    for stream in (sys.stdout, sys.stderr):
        if stream is not None:
            stream.reconfigure(encoding="utf-8", errors="replace")
    cli = argparse.ArgumentParser(description=__doc__)
    cli.add_argument("--index", type=Path)
    action = cli.add_mutually_exclusive_group(required=True)
    action.add_argument("--out", type=Path)
    action.add_argument("--review", type=Path, help="write a review JSON and labeled preview sheet")
    action.add_argument("--raw", choices=("pack", "unpack", "delete"),
                        help="only archive, restore or delete the raw frames of --index")
    action.add_argument("--compact-folder", type=Path, help="archive the raw frames of every finished recording here")
    action.add_argument("--scan-space", type=Path, metavar="CAPTURE_DIR",
                        help="0.8: what this folder holds that no export needs, as JSON")
    action.add_argument("--clean-space", type=Path, metavar="CAPTURE_DIR", help="0.8: remove what --what names")
    action.add_argument("--add-formats", type=Path, metavar="EXPORT_DIR",
                        help="0.7: export --formats again from the raw data of --index into this existing export folder")
    action.add_argument("--scan-exports", type=Path, metavar="CAPTURE_DIR",
                        help="0.7: list generic exports with their formats and raw-data state as JSON")
    action.add_argument("--remove-exports", type=Path, metavar="CAPTURE_DIR",
                        help="0.8: move the exports listed in --list, with their raw data, into the recycle bin")
    action.add_argument("--find-ffmpeg", action="store_true", help="0.7: report the ffmpeg that would be used as JSON")
    action.add_argument("--verify-export", type=Path, metavar="EXPORT_DIR",
                        help="0.7.1: full integrity check of one generic export folder as JSON")
    action.add_argument("--still", type=Path, metavar="EXPORT_DIR",
                        help="0.8: one raw frame of --index as a transparent PNG into EXPORT_DIR/04-still")
    action.add_argument("--find-loops", type=Path, metavar="EXPORT_DIR",
                        help="where the effect of --index in EXPORT_DIR can be joined into a loop, as JSON")
    action.add_argument("--loop", type=Path, metavar="EXPORT_DIR",
                        help="make a loop of --loop-start to --loop-end as videos in a folder of its own in EXPORT_DIR")
    cli.add_argument("--loop-preview", type=Path, metavar="DIR", help="with --find-loops, write small pictures of the frames here")
    cli.add_argument("--loop-start", type=int, default=0, help="with --loop, first frame of the loop on the time line of the videos")
    cli.add_argument("--loop-end", type=int, default=0, help="with --loop, the frame after its last")
    cli.add_argument("--still-frame", type=int, default=0, help="0.8: with --still, zero-based raw frame")
    cli.add_argument("--still-backing", choices=("dark", "mid", "light"), default="dark",
                     help="0.8: with --still, the background brightness the PNG is fitted to")
    cli.add_argument("--still-preview", action="store_true",
                     help="S9: with --still, make this frame the preview picture of EXPORT_DIR instead")
    cli.add_argument("--preview", action="store_true",
                     help="S9: also write the brightest frame as a transparent preview PNG (generic recordings)")
    cli.add_argument("--still-size", type=int, default=0, help="0.8: with --still, longest edge in pixels (0: as recorded)")
    cli.add_argument("--what", default="", help="0.8: with --clean-space, verification and/or diagnostics (comma-separated)")
    cli.add_argument("--formats", default="exr",
                     help="0.7: comma-separated exr,h264,prores (generic recordings; default exr)")
    cli.add_argument("--ffmpeg", help="0.7: ffmpeg.exe path or folder (default: search PATH and common folders)")
    cli.add_argument("--overwrite", action="store_true", help="0.7: with --add-formats, regenerate formats that exist")
    cli.add_argument("--library", type=Path, help="0.8: with --scan-exports or --remove-exports, a library outside CAPTURE_DIR")
    cli.add_argument("--list", type=Path, help="0.8: with --remove-exports, a JSON list of {folder, token} as --scan-exports gave them")
    cli.add_argument("--json-out", type=Path, help="0.7: with --scan-exports, write the JSON here (stdout is size-limited)")
    cli.add_argument("--exr-precision", choices=("half", "full"), default="half")
    crop = cli.add_mutually_exclusive_group()
    crop.add_argument("--crop", action="store_true",
                      help="store only the effect bounding box as the EXR dataWindow (AE shows black outside it)")
    crop.add_argument("--no-crop", action="store_true", help="full-frame EXR layers (default since 0.6.1)")
    cli.add_argument("--coverage", action="store_true", help="also write the coverage PNG preview")
    cli.add_argument("--after-export", choices=("keep", "pack", "delete"), default="keep",
                     help="what to do with the raw frames after a successful export")
    cli.add_argument("--progress", type=Path, help="publish progress JSON to this file")
    cli.add_argument("--first", type=int, help="first raw frame, inclusive and zero-based")
    cli.add_argument("--last", type=int, help="last raw frame, inclusive and zero-based")
    cli.add_argument("--approved-review", type=Path, help="verify the selected raw frames against this saved preview")
    cli.add_argument("--replay-exe", type=Path, help="use this native replayer in a source checkout")
    cli.add_argument("--adapter-index", type=int, help="graphics adapter for an archived capture after a driver restart")
    cli.add_argument("--paced-operations", action="store_true", help="export a paced native full-viewport operation capture")
    args = cli.parse_args()
    if (args.review or args.approved_review or args.first is not None or args.last is not None) and not args.paced_operations:
        cli.error("Review and raw-frame trim require --paced-operations.")
    if args.review and (args.approved_review or args.first is not None or args.last is not None):
        cli.error("Apply --first or --last when exporting with --out.")
    if not (args.compact_folder or args.scan_exports or args.find_ffmpeg or args.verify_export or
            args.scan_space or args.clean_space or args.remove_exports) and args.index is None:
        cli.error("--index is required.")
    try:
        formats = video_layers.parse_formats(args.formats)
    except ValueError as exc:
        cli.error(str(exc))
    if args.find_ffmpeg:
        path, detail = video_layers.find_ffmpeg(args.ffmpeg)
        print(json.dumps({"path": str(path) if path else None, "version": detail if path else None,
                          "error": None if path else detail}, ensure_ascii=False))
        return
    if args.verify_export:
        try:
            print(json.dumps(verify_export(args.verify_export, args.ffmpeg), ensure_ascii=False))
        except (OSError, ValueError, json.JSONDecodeError) as exc:
            cli.exit(1, f"无法核验这个导出目录。{exc}\n")
        return
    if args.scan_exports:
        try:
            text = json.dumps(scan_exports(args.scan_exports, args.library), ensure_ascii=False)
            if args.json_out:
                temp = args.json_out.with_name(args.json_out.name + ".tmp")
                temp.write_text(text, encoding="utf-8")
                os.replace(temp, args.json_out)
            else:
                print(text)
        except OSError as exc:
            cli.exit(1, f"无法读取采集目录。{exc}\n")
        return
    if args.still:
        import still_export
        try:
            still_export.main_json(args)
        except (KeyError, OSError, RuntimeError, TypeError, ValueError) as exc:
            cli.exit(1, f"未能导出静态图。{exc}\n")
        return
    if args.find_loops or args.loop:
        import loop_export
        progress = ProgressFile(args.progress)
        atexit.register(progress.close)
        try:
            loop_export.main_json(args, formats, progress)
        except (KeyError, OSError, RuntimeError, TypeError, ValueError) as exc:
            cli.exit(1, ("没能查找循环点。" if args.find_loops else "未能做成循环。") + f"{exc}\n")
        return
    if args.scan_space:
        import space
        try:
            print(json.dumps(space.scan(args.scan_space), ensure_ascii=False))
        except OSError as exc:
            cli.exit(1, f"无法读取采集目录。{exc}\n")
        return
    progress = ProgressFile(args.progress)
    atexit.register(progress.close)  # also runs on cli.exit()
    if args.add_formats:
        try:
            summary = add_formats(args.index, args.add_formats, formats, precision=args.exr_precision,
                                  ffmpeg_path=args.ffmpeg, overwrite=args.overwrite, progress=progress)
        except FileExistsError as exc:
            cli.exit(3, f"{exc}\n")
        except (RollbackFailed, PendingRecovery) as exc:
            cli.exit(4, f"{exc}\n")
        except (KeyError, OSError, RuntimeError, TypeError, ValueError) as exc:
            cli.exit(1, f"未能重新导出，原导出目录已恢复为补导出之前的状态。{exc}\n")
        print(json.dumps(summary, ensure_ascii=False))
        return
    if args.remove_exports:
        try:
            takes = json.loads(args.list.read_bytes()) if args.list else None
            if not isinstance(takes, list) or not takes or \
                    not all(isinstance(t, dict) and isinstance(t.get("folder"), str) and t["folder"] and "token" in t for t in takes):
                raise ValueError("没有选择要删除的素材。")
            print(json.dumps(take_removal.remove(scan_exports(args.remove_exports, args.library)["exports"], takes, args.remove_exports, progress),
                             ensure_ascii=False))
        except (OSError, ValueError) as exc:
            cli.exit(1, f"没有删除任何素材。{exc}\n")
        return
    if args.clean_space:
        import space
        try:
            print(json.dumps(space.clean(args.clean_space, [k for k in args.what.split(",") if k], progress), ensure_ascii=False))
        except (OSError, ValueError) as exc:
            cli.exit(1, f"清理没有完成，录制和成品都没有受影响。{exc}\n")
        return
    if args.compact_folder or args.raw:
        try:
            if args.compact_folder:
                summary = raw_pack.compact_folder(args.compact_folder, progress)
                print(json.dumps(summary, ensure_ascii=False))
            else:
                action = {"pack": raw_pack.pack, "unpack": raw_pack.unpack, "delete": raw_pack.delete_raw}[args.raw]
                print(json.dumps(action(args.index, progress) if args.raw != "delete" else action(args.index),
                                 ensure_ascii=False))
        except (OSError, ValueError) as exc:
            cli.exit(1, f"原始数据处理未完成，原文件保持不变。{exc}\n")
        return
    program = Path(sys.executable if getattr(sys, "frozen", False) else __file__)
    try:
        if args.review:
            from operation_review import review
            from pack_fan_operations import inspect_index
            review(args.index, args.review, inspect_index, fan=True)
            return
        if args.paced_operations:
            result = export_paced(args.index, args.out, args.first, args.last, args.approved_review,
                                  precision=args.exr_precision, crop=args.crop, coverage=args.coverage,
                                  progress=progress, raw_action=None if args.after_export == "keep" else args.after_export,
                                  formats=formats, ffmpeg_path=args.ffmpeg, preview=args.preview)
        else:
            result = export(args.index, args.out, args.replay_exe or program.with_name("replay_draw_packet.exe"),
                            args.adapter_index)
    except InsufficientColorEvidence as exc:
        cli.exit(2, f"地面颜色不足以校准或机位发生了变化。请在有清晰地纹的普通场地固定镜头，重录一次。{exc}\n")
    except (KeyError, OSError, RuntimeError, TypeError, ValueError) as exc:
        cli.exit(1, f"未能导出蓝扇序列。{exc}\n")
    if args.paced_operations:
        duration = len(result["timelineSourceIndices"]) / result["outputFps"]
        print(f"已保存 {len(result['sourceFrames'])} 帧，时长 {duration:.3f} 秒。" + (result.get("videoSkipped") or "") + (result.get("previewSkipped") or ""))
    else:
        print(f"已保存 {len(result['frames'])} 帧，时长 {result['timing']['durationSeconds']:.3f} 秒。")


if __name__ == "__main__":
    main()
