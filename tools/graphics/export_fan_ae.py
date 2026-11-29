"""Turn a completed native blue fan capture into an editable After Effects sequence."""
import argparse
import atexit
import hashlib
import json
import os
from pathlib import Path
import sys
import tempfile
import time

from fan_display_profile import InsufficientColorEvidence, resolve_profile
from pack_fan_sequence import pack, read_index
import raw_pack


PACED_EXPORT_SCHEMA = "fan-paced-operation-export-v2"
GENERIC_EXPORT_SCHEMA = "generic-paced-operation-export-v1"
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
        os.rename(staged, output)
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


def export_paced(index, output, first=None, last=None, approved_review=None,
                 precision="half", crop=False, coverage=False, progress=None, raw_action=None):
    from pack_fan_operations import export as export_operations
    from operation_review import verify_review

    index = index.resolve(strict=True)
    output = output.resolve()
    if output.exists():
        raise FileExistsError(f"输出目录已存在，请选择新目录。{output}")
    source = index.read_bytes()
    capture = json.loads(source)
    if capture.get("samplingMode") != "paced_qpc":
        raise ValueError("此整理模式需要原始 60 帧全画幅蓝扇录制。")
    output.parent.mkdir(parents=True, exist_ok=True)
    with tempfile.TemporaryDirectory(dir=output.parent, prefix=".fan-export-") as work:
        staged = Path(work) / "sequence"
        result = export_operations(index, staged, fps=60, whole_cycle=not capture.get("manualStopMode", False),
                                   first=first, last=last, precision=precision, crop=crop, coverage=coverage,
                                   progress=progress)
        if result["nativeIndexSha256"] != hashlib.sha256(source).hexdigest():
            raise ValueError("采集记录在导出期间发生变化。")
        verify_review(approved_review, result["nativeIndexSha256"], result["sourceFrames"])
        generic = result["format"] == "full-native-generic-ae-v1"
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
        (staged / "sequence.json").write_text(json.dumps(result, indent=2, allow_nan=False) + "\n", encoding="utf-8")
        os.rename(staged, output)
    if raw_action:
        # The export is complete and kept even if archiving the raw data fails;
        # raw_pack never deletes an original before its archive is verified.
        try:
            if raw_action == "pack":
                result["rawArchive"] = raw_pack.pack(index, progress)
            elif raw_action == "delete":
                result["rawArchive"] = {"deleted": True, **raw_pack.delete_raw(index)}
        except (OSError, ValueError) as error:
            result["rawArchive"] = {"error": str(error)}
        (output / "sequence.json").write_text(json.dumps(result, indent=2, allow_nan=False) + "\n", encoding="utf-8")
    return result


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
    if not args.compact_folder and args.index is None:
        cli.error("--index is required.")
    progress = ProgressFile(args.progress)
    atexit.register(progress.close)  # also runs on cli.exit()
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
                                  progress=progress, raw_action=None if args.after_export == "keep" else args.after_export)
        else:
            result = export(args.index, args.out, args.replay_exe or program.with_name("replay_draw_packet.exe"),
                            args.adapter_index)
    except InsufficientColorEvidence as exc:
        cli.exit(2, f"地面颜色不足以校准或机位发生了变化。请在有清晰地纹的普通场地固定镜头，重录一次。{exc}\n")
    except (KeyError, OSError, RuntimeError, TypeError, ValueError) as exc:
        cli.exit(1, f"未能导出蓝扇序列。{exc}\n")
    if args.paced_operations:
        duration = len(result["timelineSourceIndices"]) / result["outputFps"]
        print(f"已保存 {len(result['sourceFrames'])} 帧，时长 {duration:.3f} 秒。")
    else:
        print(f"已保存 {len(result['frames'])} 帧，时长 {result['timing']['durationSeconds']:.3f} 秒。")


if __name__ == "__main__":
    main()
