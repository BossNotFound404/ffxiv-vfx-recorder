"""Validate a paced m0119 ground capture and export editable linear-light image sequences."""

import argparse
import hashlib
import json
import math
from pathlib import Path
import sys
from tempfile import TemporaryDirectory

import numpy as np
from PIL import Image

from pack_fan_operations import (EDGE, HEADER, PRESENT_MAX, QPC_MAX, TILE, capture_count, decode_frame,
                                 inspect_paced_schedule, integer, preview_metadata, require_visible_target,
                                 verify_frame_size)
from pack_rt0_exr import write_rgb


ASSET = "vfx/omen/eff/m0119_trap_01t.avfx"
ASSET_SHA256 = "84cac894154232a3c63c39282341160de63c130126919c25a178eb59038cbfc5"
NATIVE_SCHEMA = "tower-native-operation-sequence-v1"
EXPORT_SCHEMA = "tower-paced-operation-export-v1"
EXPORT_FORMAT = "full-native-tower-ae-v1"
IDENTIFICATION = "isolated_selected_preview_with_ordered_draw_signatures"
FPS = 60
IMPORTER = "导入分摊塔序列.jsx"
MAX_FRAMES = 900
MAX_EDGE = 3072
MAX_PIXELS = 4194304
FULL_MASK = 0xFF
ROLE_MASKS = {"coverageDraws": 0x30, "screenDraws": 0x82, "addDraws": 0x4D}
PASSES = {
    "multiply": "01-multiply/multiply_{:06}.exr",
    "add": "02-add/add_{:06}.exr",
    "coverage": "coverage/coverage_{:06}.png",
}


def group_qualification(full, partial):
    if full:
        return "complete_and_provisional_partial_groups" if partial else "complete_groups_only"
    return "provisional_partial_groups_only" if partial else "no_matched_groups"


def inspect_index(path):
    raw = path.read_bytes()
    record = json.loads(raw)
    if (not isinstance(record, dict)
            or record.get("schema") != NATIVE_SCHEMA or record.get("captureExtent") != "full_target"
            or record.get("samplingMode") != "paced_qpc"
            or (record.get("asset"), record.get("assetSha256")) != (ASSET, ASSET_SHA256)
            or record.get("assetIdentification") != IDENTIFICATION):
        raise ValueError("Expected a native m0119 ground recording with ordered-draw provenance.")
    if record.get("status") != "complete":
        raise ValueError(f"The native take is incomplete: {record.get('status')}, Present {record.get('faultPresent')}.")
    w = integer(record, "fullTargetWidth", 1, MAX_EDGE)
    h = integer(record, "fullTargetHeight", 1, MAX_EDGE)
    if w * h > MAX_PIXELS:
        raise ValueError("Unexpected native tower pixel count.")
    grid_tiles = math.ceil(w / EDGE) * math.ceil(h / EDGE)
    count = capture_count(record, MAX_FRAMES)
    for field in ("faultPresent", "towerFaultMatchedMask", "towerFaultMissingMask", "towerFaultDrawOrdinal"):
        integer(record, field, 0, 0)
    frames = record.get("frames")
    if not isinstance(frames, list) or len(frames) != count:
        raise ValueError("The recording is missing selected native frames.")
    frequency = integer(record, "qpcFrequency", 1, QPC_MAX // (FPS * 32))
    arm_qpc = previous_qpc = integer(record, "armQpc", 1, QPC_MAX)
    first_present = integer(record, "armPresent", 0, PRESENT_MAX - count) + 1
    grid = record.get("sampleGrid")
    budget = record["requestedFrames"]
    max_observed = 16 * budget + 128
    elapsed = frequency * (15 + (budget + FPS - 1) // FPS)
    integer(grid, "maxObservedPresents", max_observed, max_observed)
    integer(grid, "maxElapsedQpcTicks", elapsed, elapsed)
    full = partial = 0
    for i, frame in enumerate(frames):
        integer(frame, "index", i, i)
        tile_count = integer(frame, "tileCount", 0, grid_tiles)
        integer(frame, "present", first_present, PRESENT_MAX)
        previous_qpc = integer(frame, "qpc", previous_qpc + 1, QPC_MAX)
        mask = integer(frame, "towerDrawMask", 0, FULL_MASK)
        missing = FULL_MASK ^ mask if mask else 0
        integer(frame, "towerMissingMask", missing, missing)
        for role, role_mask in ROLE_MASKS.items():
            expected = (mask & role_mask).bit_count()
            integer(frame, role, expected, expected)
        if frame.get("file") != f"{path.name}.frame-{i}.fanop" or (not mask and tile_count):
            raise ValueError(f"Invalid tower capture provenance at source frame {i}.")
        byte_count = HEADER.size + tile_count * TILE.itemsize
        integer(frame, "bytes", byte_count, byte_count)
        frame_path = path.parent / frame["file"]
        verify_frame_size(frame_path, frame)
        with frame_path.open("rb") as payload:
            header = payload.read(HEADER.size)
        expected_header = (b"FANOP002", w, h, EDGE, tile_count, i, frame["present"])
        if len(header) != HEADER.size or HEADER.unpack(header) != expected_header:
            raise ValueError(f"Frame header disagrees with tower source frame {i}.")
        full += mask == FULL_MASK
        partial += bool(missing)
    inspect_paced_schedule(record, frames, first_present, arm_qpc, frequency)
    integer(record, "towerGroupFrames", full, full)
    integer(record, "towerPartialGroupFrames", partial, partial)
    if record.get("manualStopMode") and record["matchedTarget"] != bool(full or partial):
        raise ValueError("Manual target identification disagrees with the recorded tower groups.")
    if (record.get("towerGroupQualification") != group_qualification(full, partial)
            or (not record.get("manualStopMode") and not (full or partial))):
        raise ValueError("The reported tower draw-group qualification disagrees with the captured draws.")
    return record, frequency, hashlib.sha256(raw).hexdigest()


def support_of(emission, gain, transmission):
    coverage = transmission != 1
    support = coverage | np.any(gain != 1, axis=-1) | np.any(emission != 0, axis=-1)
    ys = np.flatnonzero(support.any(axis=1))
    xs = np.flatnonzero(support.any(axis=0))
    bounds = [int(xs[0]), int(ys[0]), int(xs[-1]) + 1, int(ys[-1]) + 1] if xs.size else None
    return {"supportBoundsXYXYExclusive": bounds, "supportPixels": int(support.sum()),
            "coveragePixels": int(coverage.sum()), "peakLinearEmission": float(emission.max(initial=0))}


def crop_of(source, width, height, padding, full_canvas):
    bounds = [frame["supportBoundsXYXYExclusive"] for frame in source if frame["supportBoundsXYXYExclusive"] is not None]
    union = None
    if bounds:
        union = [min(b[0] for b in bounds), min(b[1] for b in bounds), max(b[2] for b in bounds), max(b[3] for b in bounds)]
    if full_canvas or union is None:
        return dict(x=0, y=0, width=width, height=height), union
    x = max(0, union[0] - padding)
    y = max(0, union[1] - padding)
    right = min(width, union[2] + padding)
    bottom = min(height, union[3] + padding)
    return dict(x=x, y=y, width=right - x, height=bottom - y), union


def checked_span(span, first, last, name):
    low, high = span
    if type(low) is not int or type(high) is not int or not first <= low <= high <= last:
        raise ValueError(f"The {name} range must be within the exported native source range {first}:{last}.")
    return low, high


def phase_metadata(frames, origin, intro, sustain):
    phases = {}
    first, last = frames[0]["index"], frames[-1]["index"]
    for name, span in (("intro", intro), ("sustain", sustain)):
        if span is None:
            continue
        low, high = checked_span(span, first, last, name)
        left, right = frames[low - first], frames[high - first]
        slot_low, slot_high = left["scheduleSlot"], right["scheduleSlot"]
        phases[name] = {"sourceRangeInclusive": [low, high], "mediaRangeInclusive": [low - first, high - first],
                        "timelineRangeInclusive": [slot_low - origin, slot_high - origin],
                        "scheduleSlotRangeInclusive": [slot_low, slot_high],
                        "durationSeconds": (slot_high - slot_low + 1) / FPS}
    return phases


def write_ae_handoff(stage, report):
    crop = report["crop"]
    first, last = report["sourceRangeInclusive"]
    config = {
        "width": report["width"], "height": report["height"], "crop": crop,
        "fps": FPS, "count": last - first + 1, "frameMap": report["timelineSourceIndices"],
        "paths": {role: media["firstFile"] for role, media in report["media"].items()},
        "take": f"{report['nativeIndexSha256'][:8]} · {first}–{last}",
        "id": "tower-m0119/1/" + "/".join(map(str, (report["nativeIndexSha256"], first, last,
                                                   crop["x"], crop["y"], crop["width"], crop["height"]))),
    }
    template = Path(__file__).with_name("tower_sequence_import.jsx").read_text(encoding="utf-8-sig")
    marker = "/*__CAPTURE_CONFIG__*/ null"
    if template.count(marker) != 1:
        raise ValueError("Invalid tower AE importer template.")
    (stage / IMPORTER).write_text(template.replace(marker, json.dumps(config, allow_nan=False)), encoding="utf-8-sig")
    (stage / "导入说明.txt").write_text(
        f"在 After Effects 选择「文件 → 脚本 → 运行脚本文件」，打开同目录的「{IMPORTER}」。\n"
        "新建空工程会自动使用 32 bpc 和线性化的 sRGB IEC61966-2.1。已有工程请先在项目设置中确认这两项。\n"
        f"合成画布 {report['width']}×{report['height']}，素材 {crop['width']}×{crop['height']}，"
        f"原画面左上坐标 ({crop['x']}, {crop['y']})。三层素材按原像素对齐。\n"
        "用自己的画面替换底部灰色背景，保持 Multiply（相乘）在背景上方、Add（相加）在 Multiply 上方。"
        "coverage 是遮挡参考，默认关闭。Multiply 已经包含遮挡。\n"
        f"原始帧 {first}–{last}，按 60 fps 播放，共 {len(config['frameMap'])} 个时间线帧。缺采样时保持前一帧。"
        "sequence.json 中的 timelineSourceIndices 从本段第 0 张素材起算，对应 sourceFrames 中的实录帧号与时间戳。\n"
        "移动时请保留整个文件夹。再次运行同一段的脚本会打开已有合成，并为离线素材从脚本旁重新链接。\n",
        encoding="utf-8-sig")


def export(index, destination, *, first=0, last=None, intro=None, sustain=None, padding=12, full_canvas=False,
           approved_review=None):
    from operation_review import verify_review
    index = index.resolve(strict=True)
    destination = destination.absolute()
    if destination.exists():
        raise FileExistsError(f"Choose a new output directory: {destination}")
    if type(padding) is not int or not 0 <= padding <= MAX_EDGE:
        raise ValueError("Padding must be a nonnegative integer within the native target edge limit.")
    record, frequency, index_hash = inspect_index(index)
    source = record["frames"]
    first, last = checked_span((first, len(source) - 1 if last is None else last), 0, len(source) - 1, "export")
    frames = source[first:last + 1]
    require_visible_target(frames)
    w, h = record["fullTargetWidth"], record["fullTargetHeight"]
    _, timing = preview_metadata(record, frames, frequency, FPS)
    phases = phase_metadata(frames, frames[0]["scheduleSlot"], intro, sustain)
    evidence = []
    for frame in frames:
        emission, gain, transmission, digest = decode_frame(index.parent / frame["file"], frame, w, h)
        evidence.append({**frame, "sha256": digest, **support_of(emission, gain, transmission)})
    verify_review(approved_review, index_hash, evidence)
    crop, support_bounds = crop_of(evidence, w, h, padding, full_canvas)
    x, y, crop_w, crop_h = (crop[key] for key in ("x", "y", "width", "height"))
    region = np.s_[y:y + crop_h, x:x + crop_w]
    report = {
        "format": EXPORT_FORMAT, "schema": EXPORT_SCHEMA, "asset": ASSET, "assetSha256": ASSET_SHA256,
        "assetIdentification": IDENTIFICATION, "nativeSchema": NATIVE_SCHEMA,
        "nativeIndex": index.name, "nativeIndexSha256": index_hash, "recordedFrames": len(source),
        "width": w, "height": h, "crop": crop, "fullCanvasRequested": full_canvas, "importer": IMPORTER,
        "cropPlacement": {"centerX": x + crop_w / 2, "centerY": y + crop_h / 2, "scale": [100, 100]},
        "supportBoundsXYXYExclusive": support_bounds, "requestedPaddingPixels": 0 if full_canvas else padding,
        "outputFps": FPS, "durationSeconds": len(timing["timelineSourceIndices"]) / FPS,
        "sourceRangeInclusive": [first, last], "sourceFrames": evidence,
        "media": {key: {"firstFile": pattern.format(1), "pattern": pattern, "frameCount": len(frames)}
                  for key, pattern in PASSES.items()},
        "phaseRanges": phases, "phaseSelection": "explicit_native_source_indices",
        "samplingMode": "paced_qpc", "qpcFrequency": frequency,
        "sampleGrid": record["sampleGrid"], "observedGamePresents": record["observedGamePresents"],
        "observedPresents": record["observedPresents"], **timing,
        "towerGroupFrames": record["towerGroupFrames"], "towerPartialGroupFrames": record["towerPartialGroupFrames"],
        "towerGroupQualification": record["towerGroupQualification"],
        "selectedGroupQualification": group_qualification(
            sum(frame["towerDrawMask"] == FULL_MASK for frame in frames),
            sum(bool(frame["towerMissingMask"]) for frame in frames)),
        "session": {key: record[key] for key in ("hostExecutable", "processId", "sessionShot", "requestToken")
                    if key in record},
        "formula": "linear scene RGB = background RGB * Multiply + Add",
        "coverage": "16-bit grayscale PNG opacity reference. Multiply already includes coverage.",
    }
    if record.get("manualStopMode"):
        report.update(manualStopMode=True, stopReason=record["stopReason"], requestedFrames=record["requestedFrames"])
    destination.parent.mkdir(parents=True, exist_ok=True)
    with TemporaryDirectory(prefix=".towerop-", dir=destination.parent) as temp:
        stage = Path(temp) / "sequence"
        for pattern in PASSES.values():
            (stage / pattern).parent.mkdir(parents=True)
        for i, frame in enumerate(evidence, 1):
            emission, gain, transmission, digest = decode_frame(index.parent / frame["file"], frame, w, h)
            if digest != frame["sha256"]:
                raise ValueError(f"The native payload changed during export: {frame['file']}")
            write_rgb(stage / PASSES["multiply"].format(i), gain[region])
            write_rgb(stage / PASSES["add"].format(i), emission[region])
            opacity = np.rint((1 - transmission[region]) * 65535).astype(np.uint16)
            Image.fromarray(opacity).save(stage / PASSES["coverage"].format(i))
        if hashlib.sha256(index.read_bytes()).hexdigest() != index_hash:
            raise ValueError("The source index changed during export.")
        (stage / "sequence.json").write_text(json.dumps(report, indent=2, allow_nan=False) + "\n", encoding="utf-8")
        write_ae_handoff(stage, report)
        if destination.exists():
            raise FileExistsError(destination)
        stage.rename(destination)
    return report


def parse_span(text):
    try:
        first, last = map(int, text.split(":"))
        return first, last
    except ValueError as error:
        raise argparse.ArgumentTypeError("Use inclusive native frame indices FIRST:LAST.") from error


def main():
    for stream in (sys.stdout, sys.stderr):
        if stream is not None:
            stream.reconfigure(encoding="utf-8", errors="replace")
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("index", type=Path)
    parser.add_argument("output", nargs="?", type=Path)
    parser.add_argument("--review", type=Path, help="write a review JSON and labeled preview sheet")
    parser.add_argument("--approved-review", type=Path, help="verify selected native frames against this preview")
    parser.add_argument("--first", type=int, help="first native source index, inclusive")
    parser.add_argument("--last", type=int, help="last native source index, inclusive")
    parser.add_argument("--intro", type=parse_span, help="optional inclusive intro range FIRST:LAST")
    parser.add_argument("--sustain", type=parse_span, help="optional inclusive sustain range FIRST:LAST")
    parser.add_argument("--padding", type=int, default=12, help="native pixels to pad the measured support crop")
    parser.add_argument("--full-canvas", action="store_true", help="write each pass at full native viewport size")
    args = parser.parse_args()
    if bool(args.output) == bool(args.review):
        parser.error("Choose an output directory or --review FILE.json.")
    if args.review and (args.approved_review or args.first is not None or args.last is not None
                        or args.intro or args.sustain or args.full_canvas):
        parser.error("Use trim and export options with an output directory.")
    try:
        if args.review:
            from operation_review import review
            review(args.index, args.review, inspect_index, fan=False)
            return
        result = export(args.index, args.output, first=0 if args.first is None else args.first, last=args.last,
                        intro=args.intro, sustain=args.sustain, padding=args.padding, full_canvas=args.full_canvas,
                        approved_review=args.approved_review)
    except (KeyError, OSError, RuntimeError, TypeError, ValueError) as error:
        parser.exit(1, f"Tower export failed: {error}\n")
    print(f"{len(result['sourceFrames'])} source frames, {result['durationSeconds']:.3f} s at {FPS} fps, "
          f"{result['crop']['width']}×{result['crop']['height']} media on {result['width']}×{result['height']} canvas")


if __name__ == "__main__":
    main()
