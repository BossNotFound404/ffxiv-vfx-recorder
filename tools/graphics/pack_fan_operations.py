"""Decode an entire native full-viewport blue-fan burst after recording has finished."""

import argparse
from bisect import bisect_right
import hashlib
import json
import math
from pathlib import Path
import os
import re
import struct
import time
from tempfile import TemporaryDirectory, mkstemp

import numpy as np
import OpenEXR
from PIL import Image

from pack_rt0_exr import write_rgb
import export_integrity
import frame_threads
import raw_pack
import recording_name
from pack_terrain_fan import ASSET, ASSET_SHA256
import video_layers


HEADER = struct.Struct("<8s6I")
EDGE = 16
TILE = np.dtype([("id", "<u4"), ("samples", "<f2", (EDGE, EDGE, 8))])
NEUTRAL = (0, 0, 0, 0, 0, 0, 0, 15)   # a sample that leaves the picture as it is
QPC_MAX = 2**63 - 1
PRESENT_MAX = 2**32 - 1
DEFAULT_IMPORTER = "导入全屏蓝扇.jsx"
GENERIC_IMPORTER = "导入通用特效序列.jsx"
GENERIC_SCHEMA = "generic-native-operation-sequence-v1"
GENERIC_KEY = re.compile(r"[0-9a-f]{16}")
MAX_GENERIC_KEYS = 128
EXR_TEMPLATE = "_ae/exr-linear-off-template.aep"
EXR_TEMPLATE_IMAGE = "_ae/exr-linear-off-template.exr"


def integer(row, key, lower, upper):
    if not isinstance(row, dict):
        raise ValueError(f"Expected a native metadata object containing {key}.")
    value = row.get(key)
    if type(value) is not int or not lower <= value <= upper:
        raise ValueError(f"Invalid {key}: {value}")
    return value


def capture_count(record, limit):
    budget = integer(record, "requestedFrames", 2, limit)
    manual = record.get("manualStopMode", False)
    if type(manual) is not bool:
        raise ValueError("Invalid manual recording mode.")
    if not manual:
        return integer(record, "observedFrames", budget, budget)
    if record.get("samplingMode") != "paced_qpc" or record.get("autoStart", False) is not False:
        raise ValueError("Invalid manual capture schedule.")
    count = integer(record, "observedFrames", 1, budget)
    integer(record, "requestedFrameCount", budget, budget)
    integer(record, "frameCount", count, count)
    integer(record, "missingRequestedFrames", 0, 0)
    if (record.get("stopReason") not in ("user", "limit") or
            (record["stopReason"] == "limit" and count != budget) or type(record.get("matchedTarget")) is not bool):
        raise ValueError("Manual capture finish metadata disagrees with the published frames.")
    return count


def target_draws(frame):
    return sum(frame.get(key, 0) for key in ("coverageDraws", "screenDraws", "addDraws"))


def require_visible_target(frames):
    if not any(target_draws(frame) and frame["tileCount"] for frame in frames):
        raise ValueError("所选帧内没有可见的目标特效。请扩大首尾范围，或在目标特效出现时重新录制。")


def preview_timing(frames, frequency, fps):
    times = [frame["qpc"] - frames[0]["qpc"] for frame in frames]
    # Hold the last sample through the first output tick at or after it.
    last_output = (times[-1] * fps + frequency - 1) // frequency
    if last_output > fps * 120:
        raise ValueError("Unexpected capture duration; inspect native timing before exporting.")
    ticks_scaled = [tick * fps for tick in times]
    mapping = [bisect_right(ticks_scaled, i * frequency) - 1 for i in range(last_output + 1)]
    return [tick / frequency for tick in times], mapping


def preview_metadata(record, frames, frequency, fps):
    if record.get("samplingMode") != "paced_qpc":
        times, mapping = preview_timing(frames, frequency, fps)
        return times, {
            "previewTiming": "observed_present_qpc",
            "timelineSourceIndices": mapping,
            "lastFramePolicy": "Hold the last observed sample through the first output tick at or after it.",
        }
    rate = record["sampleGrid"]["rate"]
    first, last = frames[0]["scheduleSlot"], frames[-1]["scheduleSlot"]
    offsets = [frame["scheduleSlot"] - first for frame in frames]
    if last - first >= rate * 120:
        raise ValueError("Unexpected capture duration; inspect the native sample schedule before exporting.")
    preview_count = ((last - first + 1) * fps + rate - 1) // rate
    mapping = [bisect_right(offsets, tick * rate // fps) - 1 for tick in range(preview_count)]
    missing = sorted(set(range(first, last + 1)) - {frame["scheduleSlot"] for frame in frames})
    first_present, last_present = frames[0]["present"], frames[-1]["present"]
    unselected = sum(row["scheduleSlot"] is None and first_present < row["present"] < last_present
                     for row in record["observedPresents"])
    return [offset / rate for offset in offsets], {
        "previewTiming": "native_schedule_slots",
        "timelineSourceIndices": mapping,
        "previewGrid": {"rate": rate, "firstScheduleSlot": first, "lastScheduleSlot": last,
                        "missingScheduleSlots": missing},
        "intentionalUnselectedPresentsInSourceRange": unselected,
        "lastFramePolicy": "End after the last scheduled source slot. Hold the prior sample at a missing slot.",
    }


def exr_template_files():
    """The AE template whose EXR item is interpreted with linear light off (0.7)."""
    folder = Path(__file__).with_name("ae")
    files = {EXR_TEMPLATE: folder / Path(EXR_TEMPLATE).name, EXR_TEMPLATE_IMAGE: folder / Path(EXR_TEMPLATE_IMAGE).name}
    return {rel: path.read_bytes() for rel, path in files.items()} if all(p.is_file() for p in files.values()) else {}


def generic_preview_files(report, times, importer):
    """0.7 generic importer: EXR and/or H.264 / ProRes dual videos."""
    w, h, fps = report["width"], report["height"], report["outputFps"]
    mapping = report["timelineSourceIndices"]
    formats = report.get("formats", ["exr"])
    name = recording_name.media_name(report)
    template = exr_template_files() if "exr" in formats else {}
    config = {"width": w, "height": h, "previewFps": fps, "previewFrames": len(mapping),
              "duration": len(mapping) / fps, "times": times, "formats": formats,
              "exr": {"multiply": "01-multiply/multiply_000001.exr", "add": "02-add/add_000001.exr"} if "exr" in formats else None,
              "name": name,
              "video": {fmt: video_layers.video_paths(fmt, name) for fmt in formats if fmt in video_layers.VIDEO_FORMATS},
              "exrTemplate": EXR_TEMPLATE if template else None}
    if report["previewTiming"] == "native_schedule_slots":
        config.update(sourceFps=report["previewGrid"]["rate"], timelineSourceIndices=mapping)
    names = {"exr": "EXR 序列（01-multiply、02-add）", "h264": "H.264 双视频（03-video 中的 .mp4）",
             "prores": "ProRes 4444 双视频（03-video 中的 .mov）"}
    guide = ((f"素材：{name}\n\n" if name else "") +
             f"本目录包含：{'、'.join(names[f] for f in formats)}。画面 {w}×{h}，{fps} fps。"
             + ("「…_预览.png」是这条素材的透明底预览图。" if report.get("preview") else "") + "\n\n"
             f"After Effects：选「文件 › 脚本 › 运行脚本文件」，运行「{importer}」。脚本会建立合成，"
             "并把工程设为「工作色彩空间：无、不线性化、不用 1.0 灰度系数混合」（已有工程会先询问）。"
             "EXR 会自动设为「线性光：关」；若自动设置失败，脚本会提示手动修改。\n\n"
             "其他软件（Premiere、DaVinci 等）使用双视频：把 multiply 放在你的画面之上并设为「正片叠底 / 相乘」，"
             "add 放在最上层并设为「相加 / 线性减淡（添加）」。不要用「滤色」代替「相加」。\n\n"
             "图层记录的是游戏后处理之前的颜色，按屏幕值直接合成。游戏之后还会提亮画面，所以明亮的特效可能比游戏里偏暗："
             "After Effects 导入时可选「相加层提亮」，默认关闭；其他软件可把 add 层提亮约 1.4 倍。很淡的特效不用提亮。"
             "视频把超过 1 的高光截断为白色，需要完整精度时请导出 EXR。\n\n"
             "如果有 04-audio 文件夹，里面是这个特效的音效（WAV）。After Effects 导入时会放到对应时间；"
             "其他软件请看其中「音效.json」里的 start（从画面第一帧起的秒数）。\n")
    files = {
        "sequence.json": json.dumps(report, indent=2, allow_nan=False).encode("utf-8") + b"\n",
        importer: Path(__file__).with_name("generic_sequence_import.jsx").read_text(encoding="utf-8-sig")
        .replace("/*__CAPTURE_CONFIG__*/ null", json.dumps(config, ensure_ascii=False)).encode("utf-8-sig"),
        "导入说明.txt": guide.encode("utf-8-sig"),
    }
    files.update(template)
    return files


def preview_files(report, times, importer):
    if importer == GENERIC_IMPORTER:
        return generic_preview_files(report, times, importer)
    w, h, fps = report["width"], report["height"], report["outputFps"]
    mapping = report["timelineSourceIndices"]
    config = {"width": w, "height": h, "previewFps": fps, "previewFrames": len(mapping),
              "duration": len(mapping) / fps, "times": times,
              "paths": {"multiply": "01-multiply/multiply_000001.exr", "add": "02-add/add_000001.exr"}}
    if report["previewTiming"] == "native_schedule_slots":
        config.update(sourceFps=report["previewGrid"]["rate"], timelineSourceIndices=mapping)
        timing = f"实速预览使用 {fps} fps。原采样时点缺帧时保持上一张。"
    else:
        timing = f"实速预览按游戏计时在 {fps} fps 时间线上播放。"
    template = Path(__file__).with_name("fan_sequence_import.jsx").read_text(encoding="utf-8-sig")
    guide = (f"采样范围 {w}×{h}。在 AE 中运行「{importer}」。"
             f"逐帧合成保留全部 {len(report['sourceFrames'])} 张原帧。{timing}"
             "可在逐帧合成底部加入自己的背景。时间线自上而下放 Add（相加）、Multiply（相乘）和你的底图。"
             + ("Multiply 已包含逐帧暗底，coverage 目录用于单独查看遮挡。" if report.get("coverageWritten", True)
                else "Multiply 已包含逐帧暗底。")
             + ("每张 EXR 只保存特效所在区域，画布仍为全尺寸，导入 AE 后位置不变。" if report.get("exrCrop") else "") +
             "素材记录游戏后处理前的线性光，游戏画面中的辉光和色调映射会影响最终外观。\n")
    return {
        "sequence.json": json.dumps(report, indent=2, allow_nan=False).encode("utf-8") + b"\n",
        importer: template.replace("/*__CAPTURE_CONFIG__*/ null", json.dumps(config)).encode("utf-8-sig"),
        "导入说明.txt": guide.encode("utf-8-sig"),
    }


def inspect_paced_schedule(record, frames, first, arm_qpc, frequency):
    grid = record.get("sampleGrid")
    if not isinstance(grid, dict):
        raise ValueError("Missing paced capture sample grid.")
    integer(grid, "originQpc", arm_qpc, arm_qpc)
    rate = integer(grid, "rate", 60, 60)
    tolerance = integer(grid, "earlyToleranceQpcTicks", frequency // 1000, frequency // 1000)
    max_observed = integer(grid, "maxObservedPresents", len(frames), PRESENT_MAX - first + 1)
    max_elapsed = integer(grid, "maxElapsedQpcTicks", 1, QPC_MAX)
    observed = integer(record, "observedGamePresents", len(frames), max_observed)
    ledger = record.get("observedPresents")
    if not isinstance(ledger, list) or len(ledger) != observed:
        raise ValueError("The paced capture Present ledger is incomplete.")

    auto_start = record.get("autoStart", False)
    if type(auto_start) is not bool or (not auto_start and ("triggerPresent" in record or "requestPresent" in record)):
        raise ValueError("Invalid automatic trigger metadata.")
    fan_preroll = auto_start and record.get("schema") == "fan-native-operation-sequence-v2"
    if auto_start:
        integer(record, "requestPresent", 1, first - (1 if fan_preroll else 2))
        trigger = first + int(fan_preroll)
        integer(record, "triggerPresent", trigger, trigger)
        if fan_preroll:
            if len(frames) < 3 or frames[0]["tileCount"] or frames[1]["present"] != trigger:
                raise ValueError("The automatic fan capture lacks its measured leading neutral frame or first draw.")
            roles = ("coverageDraws", "screenDraws", "addDraws")
            for role in roles:
                integer(frames[0], role, 0, 0)
            if not sum(integer(frames[1], role, 0, PRESENT_MAX) for role in roles):
                raise ValueError("No supported fan draw was recorded at the trigger Present.")
        elif not frames[0].get("towerDrawMask") or not record.get("towerGroupFrames"):
            raise ValueError("The automatic tower capture has no confirmed ordered draw group.")
        elif not any(frame["tileCount"] for frame in frames):
            raise ValueError("The triggered tower produced no visible pixels during the recording.")

    phase_qpc, phase_slot = arm_qpc, 0
    previous_qpc, last_slot, selected = arm_qpc, -1, 0
    for i, row in enumerate(ledger):
        present = integer(row, "present", first + i, first + i)
        qpc = integer(row, "qpc", previous_qpc + 1, min(arm_qpc + max_elapsed, QPC_MAX))
        # The capture is armed for the next draw interval, so scheduling uses
        # the previous Present's QPC. The selected frame keeps its own QPC.
        if fan_preroll and i == 1:
            # The draw detector observes every Present before the first draw.
            # Force that actual interval onto slot one, even above 60 game FPS.
            phase_qpc, phase_slot = previous_qpc, 1
        eligible_slot = phase_slot + (previous_qpc - phase_qpc + tolerance) * rate // frequency
        expected_slot = eligible_slot if eligible_slot > last_slot else None
        slot = row.get("scheduleSlot")
        if ("scheduleSlot" not in row or (slot is not None and type(slot) is not int)
                or slot != expected_slot):
            raise ValueError(f"Paced selection disagrees with the QPC schedule at Present {present}.")
        if slot is not None:
            if selected == len(frames):
                raise ValueError("A scheduled Present has no published native frame.")
            frame = frames[selected]
            integer(frame, "scheduleSlot", slot, slot)
            integer(frame, "selectionQpc", previous_qpc, previous_qpc)
            if frame["qpc"] != qpc or frame["present"] != present:
                raise ValueError(f"Paced frame {selected} disagrees with its selected Present or timing.")
            last_slot = slot
            selected += 1
        previous_qpc = qpc
    if selected != len(frames) or ledger[-1]["scheduleSlot"] is None:
        raise ValueError("The paced ledger must end on the final saved Present.")
    integer(grid, "missedSlots", last_slot + 1 - selected, last_slot + 1 - selected)


def inspect_index(path):
    raw = path.read_bytes()
    record = json.loads(raw)
    generic = record.get("schema") == GENERIC_SCHEMA
    if generic:
        keys = record.get("genericKeys")
        if (record.get("captureExtent") != "full_target" or record.get("status") != "complete"
                or not isinstance(keys, list) or not 1 <= len(keys) <= MAX_GENERIC_KEYS or len(set(keys)) != len(keys)
                or not all(isinstance(k, str) and GENERIC_KEY.fullmatch(k) for k in keys)
                or record.get("layerModel") != "affine_rgb_black_white_plates_gray_check"
                or not record.get("manualStopMode")):
            raise ValueError("Expected a complete full-viewport native generic operation recording.")
    elif (record.get("schema") != "fan-native-operation-sequence-v2"
            or record.get("captureExtent") != "full_target" or record.get("status") != "complete"
            or (record.get("asset"), record.get("assetSha256")) != (ASSET, ASSET_SHA256)):
        raise ValueError("Expected a complete full-viewport native blue-fan operation recording.")
    w = integer(record, "fullTargetWidth", 1, 2560)
    h = integer(record, "fullTargetHeight", 1, 2560)
    if w * h > 2560 * 1440:
        raise ValueError("Unexpected native pixel count.")
    grid_size = math.ceil(w / EDGE) * math.ceil(h / EDGE)
    count = capture_count(record, 360)
    frames = record.get("frames")
    integer(record, "faultPresent", 0, 0)
    if not isinstance(frames, list) or len(frames) != count:
        raise ValueError("Frames are missing or a native capture fault was recorded.")
    frequency = integer(record, "qpcFrequency", 1, QPC_MAX)
    arm_qpc = previous = integer(record, "armQpc", 1, QPC_MAX)
    first = integer(record, "armPresent", 0, PRESENT_MAX - count) + 1
    mode = record.get("samplingMode", "native_every_present")
    if mode not in ("native_every_present", "paced_qpc"):
        raise ValueError(f"Unsupported native sampling mode: {mode}")
    if record.get("autoStart") and mode != "paced_qpc":
        raise ValueError("An automatic fan capture requires its paced trigger ledger.")
    if mode == "native_every_present" and any(key in record for key in
                                             ("sampleGrid", "observedGamePresents", "observedPresents")):
        raise ValueError("An every-Present recording cannot contain a paced capture ledger.")
    for i, frame in enumerate(frames):
        tile_count = integer(frame, "tileCount", 0, grid_size)
        if record.get("manualStopMode"):
            for role in ("coverageDraws", "screenDraws", "addDraws"):
                integer(frame, role, 0, PRESENT_MAX)
            if generic and (integer(frame, "genericDraws", 0, PRESENT_MAX) != frame["addDraws"]
                            or type(frame.get("affineMismatch")) is not bool):
                raise ValueError(f"Invalid generic draw ledger at source frame {i}.")
            if tile_count and not target_draws(frame):
                raise ValueError("A visible manual frame has no matching fan draws.")
        ticks = integer(frame, "qpc", previous + 1, QPC_MAX)
        present = integer(frame, "present", first, PRESENT_MAX)
        integer(frame, "index", i, i)
        if ((mode == "native_every_present" and (present != first + i
                    or "scheduleSlot" in frame or "selectionQpc" in frame))
                or frame["file"] != f"{path.name}.frame-{i}.fanop"
                or frame["bytes"] != HEADER.size + tile_count * TILE.itemsize):
            raise ValueError(f"Invalid identity, geometry or payload size at source frame {i}.")
        previous = ticks
    if record.get("manualStopMode") and record["matchedTarget"] != any(map(target_draws, frames)):
        raise ValueError("Manual target identification disagrees with the recorded fan draws.")
    if mode == "paced_qpc":
        inspect_paced_schedule(record, frames, first, arm_qpc, frequency)
        for frame in frames:
            frame_path = path.parent / frame["file"]
            verify_frame_size(frame_path, frame)
    return record, frequency, hashlib.sha256(raw).hexdigest()


def move_with_retry(source, target, attempts=40, delay=0.25, replace=False):
    """Rename a file or directory, retrying while Windows reports a transient lock.

    Antivirus and indexing services briefly open freshly written files; renaming
    their folder then fails with WinError 5 although nothing is wrong (0.7.0-dev
    test: a 720-file EXR re-export). os.rename keeps "target must not exist".
    """
    for attempt in range(attempts):
        try:
            (os.replace if replace else os.rename)(source, target)
            return
        except PermissionError:
            if attempt == attempts - 1:
                raise
            time.sleep(delay)


def write_manifest(folder, report):
    """Replace sequence.json in one step: a reader sees the old or the new one, never half of it (S9b)."""
    handle, temp = mkstemp(prefix=".sequence.", suffix=".partial", dir=folder)
    try:
        with os.fdopen(handle, "w", encoding="utf-8", newline="\n") as stream:
            stream.write(json.dumps(report, indent=2, allow_nan=False) + "\n")
        move_with_retry(temp, Path(folder) / "sequence.json", replace=True)
    finally:
        Path(temp).unlink(missing_ok=True)


def verify_frame_size(path, frame):
    # 0.6: a frame may live in the recording's lossless .fanpack archive.
    escaped = path.exists() and path.resolve(strict=True).parent != path.parent.resolve()
    if escaped or raw_pack.frame_size(path) != frame["bytes"]:
        raise ValueError(f"Missing or mismatched frame payload: {path.name}")


def peak_memory_bytes():
    """Peak resident memory of this process (for the 0.6 performance record)."""
    try:
        if os.name == "nt":
            import ctypes
            from ctypes import wintypes

            class Counters(ctypes.Structure):
                _fields_ = [("cb", wintypes.DWORD), ("PageFaultCount", wintypes.DWORD),
                            ("PeakWorkingSetSize", ctypes.c_size_t), ("WorkingSetSize", ctypes.c_size_t),
                            ("QuotaPeakPagedPoolUsage", ctypes.c_size_t), ("QuotaPagedPoolUsage", ctypes.c_size_t),
                            ("QuotaPeakNonPagedPoolUsage", ctypes.c_size_t), ("QuotaNonPagedPoolUsage", ctypes.c_size_t),
                            ("PagefileUsage", ctypes.c_size_t), ("PeakPagefileUsage", ctypes.c_size_t)]
            counters = Counters()
            counters.cb = ctypes.sizeof(Counters)
            psapi = ctypes.WinDLL("psapi")
            psapi.GetProcessMemoryInfo.argtypes = [wintypes.HANDLE, ctypes.POINTER(Counters), wintypes.DWORD]
            kernel = ctypes.WinDLL("kernel32")
            kernel.GetCurrentProcess.restype = wintypes.HANDLE
            if psapi.GetProcessMemoryInfo(kernel.GetCurrentProcess(), ctypes.byref(counters), counters.cb):
                return int(counters.PeakWorkingSetSize)
            return None
        import resource
        return int(resource.getrusage(resource.RUSAGE_SELF).ru_maxrss) * 1024
    except (OSError, AttributeError, ImportError, ValueError):
        return None


def write_layer(path, values, identity, precision="half", crop=True):
    """Write one RGB EXR layer and verify it reads back exactly.

    precision "half" stores 16-bit floats (Add is already half on the GPU, so it
    is lossless; Multiply is rounded to half). "full" keeps float32 like 0.5.2.
    crop stores only the bounding box of pixels that differ from the neutral
    value (1 for Multiply, 0 for Add); the display window stays full size, so
    the layer keeps its canvas position in AE.
    Returns (stored_pixels, data_window) for the export record.
    """
    pixels = values.astype(np.float16 if precision == "half" else np.float32)
    h, w = pixels.shape[:2]
    x0, y0, x1, y1 = 0, 0, w - 1, h - 1
    if crop:
        ys, xs = np.nonzero(np.any(pixels != identity, axis=2))
        if len(ys):
            x0, y0, x1, y1 = int(xs.min()), int(ys.min()), int(xs.max()), int(ys.max())
        else:
            x0 = y0 = x1 = y1 = 0
        pixels = np.ascontiguousarray(pixels[y0:y1 + 1, x0:x1 + 1])
    header = {"compression": OpenEXR.ZIP_COMPRESSION, "type": OpenEXR.scanlineimage,
              "dataWindow": (np.array([x0, y0], np.int32), np.array([x1, y1], np.int32)),
              "displayWindow": (np.array([0, 0], np.int32), np.array([w - 1, h - 1], np.int32))}
    with OpenEXR.File(header, {"RGB": pixels}) as image:
        image.write(str(path))
    with OpenEXR.File(str(path)) as image:
        same = np.array_equal(pixels, image.channels()["RGB"].pixels)
        window = [int(v) for corner in image.header()["dataWindow"] for v in corner]
    if not same or window != [x0, y0, x1, y1]:
        raise ValueError(f"{path.name} failed the EXR round trip.")
    return pixels.shape[0] * pixels.shape[1], [x0, y0, x1, y1]


def read_tiles(path, frame, w, h):
    verify_frame_size(path, frame)
    raw = raw_pack.frame_bytes(path)
    expected = (b"FANOP002", w, h, EDGE, frame["tileCount"], frame["index"], frame["present"])
    if len(raw) != frame["bytes"] or HEADER.unpack_from(raw) != expected:
        raise ValueError(f"Frame header disagrees with the index: {path.name}")
    records = np.frombuffer(raw, TILE, offset=HEADER.size)
    tiles_x, tiles_y = math.ceil(w / EDGE), math.ceil(h / EDGE)
    ids = records["id"]
    if np.any(ids >= tiles_x * tiles_y) or len(np.unique(ids)) != len(ids):
        raise ValueError(f"Invalid tile IDs in {path.name}")
    return records, hashlib.sha256(raw).hexdigest()


def decode_frame(path, frame, w, h):
    records, digest = read_tiles(path, frame, w, h)
    ids = records["id"]
    tiles_x, tiles_y = math.ceil(w / EDGE), math.ceil(h / EDGE)
    # Keep the full spatial extent. Zero emission and unit transmission/gain
    # are the native neutral values for every omitted tile.
    canvas = np.empty((tiles_y * EDGE, tiles_x * EDGE, 8), np.float16)
    canvas[..., :7] = 0
    canvas[..., 7] = 15
    blocks = canvas.reshape(tiles_y, EDGE, tiles_x, EDGE, 8).swapaxes(1, 2)
    blocks[ids // tiles_x, ids % tiles_x] = records["samples"]
    emission, gain, transmission = decode_samples(canvas[:h, :w], path)
    return emission, gain, transmission, digest


def decode_samples(pixels, path):
    if not np.isfinite(pixels).all():
        raise ValueError(f"Nonfinite native sample in {path.name}")
    flags = pixels[..., 7].astype(np.uint8)
    if not np.array_equal(flags, pixels[..., 7]) or np.any(flags > 15):
        raise ValueError(f"Invalid complementary encoding in {path.name}")
    controls = pixels[..., 3:7].astype(np.float32)
    for channel in range(4):
        data = controls[..., channel]
        np.subtract(1.0, data, out=data, where=(flags & (1 << channel)) != 0)
    transmission = controls[..., 0]
    if np.any(transmission < 0) or np.any(transmission > 1):
        raise ValueError(f"Invalid native coverage in {path.name}")
    return pixels[..., :3], controls[..., 1:], transmission


def decode_tiles(path, frame, w, h):
    """decode_frame for the recorded tiles alone, (tile, EDGE, EDGE, ...); every other pixel is neutral."""
    records, digest = read_tiles(path, frame, w, h)
    ids, samples = records["id"], records["samples"]
    tiles_x, tiles_y = math.ceil(w / EDGE), math.ceil(h / EDGE)
    beyond = []   # the last tiles can reach out of the picture; what they hold there does not count
    if w % EDGE:
        beyond.append((ids % tiles_x == tiles_x - 1, np.s_[:, :, w % EDGE:]))
    if h % EDGE:
        beyond.append((ids // tiles_x == tiles_y - 1, np.s_[:, h % EDGE:]))
    if beyond:
        samples = samples.copy()
        for last, outside in beyond:
            part = samples[last]
            part[outside] = NEUTRAL
            samples[last] = part
    return ids, *decode_samples(samples, path), digest


def tile_picture(ids, tiles, neutral, w, h):
    """A whole 16-bit RGB picture from its quantized tiles."""
    tiles_x, tiles_y = math.ceil(w / EDGE), math.ceil(h / EDGE)
    canvas = np.full((tiles_y * EDGE, tiles_x * EDGE, 3), neutral, "<u2")
    canvas.reshape(tiles_y, EDGE, tiles_x, EDGE, 3).swapaxes(1, 2)[ids // tiles_x, ids % tiles_x] = tiles
    return canvas[:h, :w].tobytes()


def video_frame(path, frame, w, h, find_brightest):
    """What a frame gives the videos, the search for the brightest one and the look at the edge: the same bytes and
    numbers as from decode_frame, without going over the empty part of the picture. Runs on several threads."""
    ids, emission, gain, trans, digest = decode_tiles(path, frame, w, h)
    emission = np.asarray(emission, np.float32)
    layers = {name: (tile_picture(ids, video_layers.quantize(data), neutral, w, h), video_layers.out_of_range(data))
              for name, data, neutral in (("multiply", gain, 65535), ("add", emission, 0))}
    light = area = None
    if find_brightest and frame["tileCount"]:
        try:
            light = BrightestFrame.light_of(emission)
            if not light:
                area = BrightestFrame.area_of(emission, gain, trans)
        except MemoryError as error:
            light = error   # ends the search, not the export
    edge = EdgeContact.count(*(EdgeContact.lines(np.frombuffer(layers[name][0], "<u2").reshape(h, w, 3))
                               for name in ("multiply", "add")))
    return digest, layers, light, area, edge


def cycle_bounds(frames, *, first_only=False):
    """Choose one run with measured neutral frames on both sides."""
    candidates = []
    start = None
    roles = ("coverageDraws", "screenDraws", "addDraws")
    for i, frame in enumerate(frames):
        if frame["tileCount"] > 0:
            if start is None:
                start = i
        elif start is not None:
            if start > 0:
                group = frames[start:i]
                if all(any(f.get(role, 0) for f in group) for role in roles):
                    candidates.append((sum(f["tileCount"] for f in group), start - 1, i))
            if first_only:
                break
            start = None
        elif first_only and i > 1 and not any(frame.get(role, 0) for role in roles):
            # The trigger draw and its successors disappeared without any
            # visible contribution. Do not borrow a later cast of the asset.
            break
    if not candidates:
        raise ValueError("No whole fan cycle with neutral frames before and after all three draw roles.")
    _, first, last = max(candidates)
    return first, last


class EdgeContact:
    """Whether the effect goes on beyond the picture, asked of the outermost pixels of every frame.

    Set by 103 recordings: a glow of 4 % that is cut off cannot be seen, nor is a spark missed that leaves
    the picture (up to 7 pixels wide at 1440 lines).
    """

    VISIBLE = 0.075

    def __init__(self, height):
        self.wide = max(1, height // 90)
        self.frames, self.strongest = 0, 0.0

    @staticmethod
    def lines(picture):
        return np.concatenate((picture[0], picture[-1], picture[:, 0], picture[:, -1]))

    @classmethod
    def count(cls, multiply, add):
        """From quantized lines: how many pixels show something, and the most any of them holds (0 to 1)."""
        shown = np.maximum(65535 - multiply, add).max(axis=1)
        return int(np.count_nonzero(shown >= cls.VISIBLE * 65535)), int(shown.max()) / 65535

    @classmethod
    def measure(cls, gain, emission):
        return cls.count(*(video_layers.quantize(cls.lines(layer)) for layer in (gain, emission)))

    def add(self, pixels, strongest):
        self.frames += pixels >= self.wide
        self.strongest = max(self.strongest, strongest)

    def report(self):
        return {"visibleFrames": self.frames, "strongest": round(self.strongest, 4)}


class BrightestFrame:
    """The frame operation_review would pick: most emitted light, then the larger visible area.

    It only serves the preview picture, so a failure here (S9b) ends the search and not the export.
    """

    def __init__(self, folder, width, height):
        self.folder, self.size = folder, (width, height)
        self.index = self.problem = self.frame = self.area = None
        self.light = -1.0

    @staticmethod
    def light_of(emission):
        # The samples are half floats, so this sum is exact and does not depend on their order.
        return float(np.einsum("ij->j", np.maximum(emission, 0).reshape(-1, 3), dtype=np.float64) @ [0.2126, 0.7152, 0.0722])

    @staticmethod
    def area_of(emission, gain, trans):
        return int(np.count_nonzero(np.any(emission != 0, axis=-1) | np.any(gain != 1, axis=-1) | (trans != 1)))

    def add(self, frame, emission, gain, trans):
        """Returns the single-precision emission when it got that far, for the caller to reuse."""
        if self.problem:
            return None
        shown = None
        try:
            shown = np.asarray(emission, np.float32)
            self._weigh(frame, self.light_of(shown), lambda: self.area_of(emission, gain, trans))
        except (MemoryError, OSError, ValueError) as error:
            self._give_up(error)
        return shown

    def add_measured(self, frame, light, area):
        """The same for a frame whose light is known; its area may be None as long as it is not needed."""
        if self.problem:
            return
        try:
            if isinstance(light, Exception):
                raise light
            self._weigh(frame, light, lambda: self._area_again(frame) if area is None else area)
        except (MemoryError, OSError, ValueError) as error:
            self._give_up(error)

    def _give_up(self, error):
        self.index, self.problem = None, f"无法比较各帧的亮度：{type(error).__name__} {error}"

    def _area_again(self, frame):
        return self.area_of(*decode_frame(self.folder / frame["file"], frame, *self.size)[:3])

    def _weigh(self, frame, light, measure):
        if light < self.light:
            return
        area = None
        if light == self.light or not light:   # the area only decides between equally bright frames
            area = measure()
            if not area:
                return
            if light == self.light:
                if self.area is None:
                    self.area = self._area_again(self.frame)
                if area <= self.area:
                    return
        self.light, self.area, self.frame, self.index = light, area, frame, frame["index"]


def export(index, destination, fps, whole_cycle=False, *, first=None, last=None,
           precision="half", crop=False, coverage=False, progress=None, formats=("exr",), ffmpeg=None,
           name=None, label=None, find_brightest=False):
    """name: prefix of the video files (S9); label: what was recorded, kept in sequence.json;
    find_brightest: also report the frame the review would show first, for the preview picture."""
    if precision not in ("half", "full"):
        raise ValueError("EXR precision must be half or full.")
    formats = video_layers.parse_formats(",".join(formats))
    videos = [f for f in formats if f in video_layers.VIDEO_FORMATS]
    started = time.perf_counter()
    index = index.resolve(strict=True)
    destination = destination.absolute()
    record, frequency, index_hash = inspect_index(index)
    if destination.exists() or not 1 <= fps <= 99:
        raise ValueError("Choose a new directory and an AE preview frame rate from 1 to 99.")
    if videos and record["schema"] != GENERIC_SCHEMA:
        raise ValueError("视频导出只用于通用录制。")
    if videos and ffmpeg is None:
        raise ValueError("视频导出需要 ffmpeg。")
    frames = record["frames"]
    if first is not None or last is not None:
        whole_cycle = False
    if whole_cycle:
        first, last = cycle_bounds(frames, first_only=record.get("autoStart") is True)
    else:
        first = 0 if first is None else first
        last = len(frames) - 1 if last is None else last
        if type(first) is not int or type(last) is not int or not 0 <= first <= last < len(frames):
            raise ValueError("所选首尾帧超出本次录制的范围。")
    frames = frames[first:last + 1]
    if record.get("manualStopMode") or record.get("samplingMode") == "paced_qpc":
        require_visible_target(frames)
    w, h = record["fullTargetWidth"], record["fullTargetHeight"]
    times, timing_fields = preview_metadata(record, frames, frequency, fps)
    destination.parent.mkdir(parents=True, exist_ok=True)
    exr = "exr" in formats
    # 0.7: videos play in real time, so each source frame is repeated for every
    # preview tick that holds it (the EXR importer does the same with time remapping).
    mapping = timing_fields["timelineSourceIndices"]
    repeats = [0] * len(frames)
    for source in mapping:
        repeats[source] += 1
    with TemporaryDirectory(prefix=".fanop-", dir=destination.parent) as work:
        stage = Path(work) / "sequence"
        stage.mkdir(parents=True)
        for folder in (("01-multiply", "02-add") if exr else ()) + (("coverage",) if coverage else ()):
            (stage / folder).mkdir(parents=True)
        source_evidence = []
        windows = {"multiply": [], "add": []}
        stored = 0
        writers = video_layers.LayerVideos(ffmpeg, videos, w, h, fps, stage, name) if videos else None
        brightest = BrightestFrame(index.parent, w, h) if find_brightest and record["schema"] == GENERIC_SCHEMA else None
        edge = EdgeContact(h)
        # Videos alone need only the recorded tiles; image sequences go over the whole picture.
        by_tiles = writers is not None and not exr and not coverage
        # Measured: 4.3 times the stored frame while it is worked on, then its two pictures.
        ready = frame_threads.in_order(
            lambda f: video_frame(index.parent / f["file"], f, w, h, brightest is not None), frames,
            frame_threads.workers(5 * max(f["bytes"] for f in frames) + 12 * w * h)) if by_tiles else None
        try:
            for i, frame in enumerate(frames):
                if by_tiles:
                    sha, layers, light, area, contact = next(ready)
                else:
                    emission, gain, trans, sha = decode_frame(index.parent / frame["file"], frame, w, h)
                    contact = EdgeContact.measure(gain, emission)
                edge.add(*contact)
                sample = {"index": frame["index"], "present": frame["present"], "qpc": frame["qpc"], "sha256": sha}
                if record.get("samplingMode") == "paced_qpc":
                    sample.update(scheduleSlot=frame["scheduleSlot"], selectionQpc=frame["selectionQpc"])
                source_evidence.append(sample)
                if by_tiles:
                    if light is not None:
                        brightest.add_measured(frame, light, area)
                    writers.write_ready(layers, repeats[i])
                    if progress:
                        progress("export", i + 1, len(frames))
                    continue
                shown = None
                if brightest and frame["tileCount"]:
                    # Single precision once: the video writers below need the same conversion.
                    shown = brightest.add(frame, emission, gain, trans)
                tag = f"{i+1:06}"
                if exr:
                    n, window = write_layer(stage / "01-multiply" / f"multiply_{tag}.exr", gain, 1.0, precision, crop)
                    stored += n
                    windows["multiply"].append(window)
                    n, window = write_layer(stage / "02-add" / f"add_{tag}.exr", emission, 0.0, precision, crop)
                    stored += n
                    windows["add"].append(window)
                if writers:
                    writers.write(gain, emission if shown is None else shown, repeats[i])
                if coverage:
                    alpha = np.rint(np.clip(1 - trans, 0, 1) * 65535).astype(np.uint16)
                    Image.fromarray(alpha).save(stage / "coverage" / f"coverage_{tag}.png")
                if progress:
                    progress("export", i + 1, len(frames))
            if writers:
                if progress:
                    progress("video", 1, 1)
                video_summary = writers.close(len(mapping))
        except BaseException:
            if writers:
                writers.abort()
            raise
        finally:
            if ready:
                ready.close()
        if hashlib.sha256(index.read_bytes()).hexdigest() != index_hash:
            raise ValueError("The source index changed during export.")
        generic = record["schema"] == GENERIC_SCHEMA
        report = {"format": "full-native-generic-ae-v1" if generic else "full-native-fan-ae-v2",
                  "width": w, "height": h, "outputFps": fps,
                  "host": record["hostExecutable"], "nativeIndex": index.name, "nativeIndexSha256": index_hash,
                  "recordedFrames": record["observedFrames"], "sourceRangeInclusive": [first, last],
                  "wholeCycle": whole_cycle,
                  "samplingMode": record.get("samplingMode", "native_every_present"),
                  "qpcFrequency": frequency, "sourceFrames": source_evidence, **timing_fields,
                  "formula": "linear RGBA16F scene RGB (before game post) approximated by background * Multiply + Add. "
                             "Coverage PNG is a separate measurement; the Multiply pass already includes dark backing."}
        output_bytes = sum(p.stat().st_size for p in stage.rglob("*") if p.is_file())
        report.update(exrPrecision=precision, exrCrop=crop, coverageWritten=coverage,
                      dataWindows=windows,
                      performance={"exportSeconds": round(time.perf_counter() - started, 3),
                                   "peakMemoryBytes": peak_memory_bytes(), "imageBytes": output_bytes,
                                   "storedPixelFraction": round(stored / (2 * len(frames) * w * h), 4)})
        if precision == "half":
            report["formula"] += " 0.6: EXR layers are stored as half floats (Add exactly; Multiply rounded to half)."
        if crop:
            report["formula"] += " Each EXR stores only its non-neutral bounding box (dataWindow) on the full display window."
        if report["samplingMode"] == "paced_qpc":
            report.update(sampleGrid=record["sampleGrid"], observedGamePresents=record["observedGamePresents"],
                          intentionalUnselectedPresents=record["observedGamePresents"] - record["observedFrames"],
                          observedPresents=record["observedPresents"])
        if record.get("autoStart"):
            report.update(autoStart=True, requestPresent=record["requestPresent"], triggerPresent=record["triggerPresent"])
        if record.get("manualStopMode"):
            report.update(manualStopMode=True, stopReason=record["stopReason"], requestedFrames=record["requestedFrames"])
        if generic:
            # The gray plate is an independent per-frame check of the affine
            # model; flagged frames stay in the sequence and are listed.
            report.update(genericKeys=record["genericKeys"], layerModel=record["layerModel"],
                          affineMismatchSourceFrames=[f["index"] for f in frames if f["affineMismatch"]],
                          formula="linear scene RGB (before game post) = background * Multiply + Add, measured by "
                                  "replaying the selected draws with the game's own blend state onto black and white "
                                  "plates; coverage PNG is an approximate preview (1 - mean Multiply).")
            # 0.7: formats are chosen independently; videos hold display values
            # clipped to [0, 1] (see video_layers.py for the locked encoder).
            report.update(formats=formats, previewSourceTimes=times, edge=edge.report())
            if not exr:
                report.update(exrPrecision=None, dataWindows=None)
            if videos:
                report.update(video=video_summary, videoClippedPixels=writers.clipped,
                              ffmpeg={"path": str(ffmpeg), "version": video_layers.ffmpeg_version(ffmpeg)})
            # 0.7.1: name, size and SHA-256 of every layer file, so a later scan
            # can tell a complete export from a damaged one.
            report["integrity"] = export_integrity.record(stage, formats, len(frames), name)
            if brightest and brightest.index is not None:
                report["brightestFrame"] = brightest.index
            elif brightest and brightest.problem:
                report["brightestSkipped"] = brightest.problem
            if name:
                report["mediaName"] = name
            if label:
                report["label"] = label
        for name, data in preview_files(report, times, GENERIC_IMPORTER if generic else DEFAULT_IMPORTER).items():
            (stage / name).parent.mkdir(parents=True, exist_ok=True)
            (stage / name).write_bytes(data)
        move_with_retry(stage, destination)
    return report


def refresh_paced_preview(index, destination, backup):
    """Refresh an existing matching export in place without touching image sequences."""
    index, destination = index.resolve(strict=True), destination.resolve(strict=True)
    record, frequency, index_hash = inspect_index(index)
    existing = (destination / "sequence.json").read_bytes()
    report = json.loads(existing)
    if (record.get("samplingMode") != "paced_qpc" or report.get("samplingMode") != "paced_qpc"
            or report.get("format") != "full-native-fan-ae-v2" or report.get("nativeIndex") != index.name
            or report.get("nativeIndexSha256") != index_hash):
        raise ValueError("The existing export must match the original paced capture index.")
    source = record["frames"]
    first, last = report["sourceRangeInclusive"]
    if type(first) is not int or type(last) is not int or not 0 <= first <= last < len(source):
        raise ValueError("Unexpected source range in the existing export.")
    frames = source[first:last + 1]
    if ((report["width"], report["height"]) != (record["fullTargetWidth"], record["fullTargetHeight"])
            or report["qpcFrequency"] != frequency or len(report["sourceFrames"]) != len(frames)):
        raise ValueError("The existing export dimensions, clock or source frame count differ.")
    for source_frame, saved in zip(frames, report["sourceFrames"]):
        keys = ("index", "present", "qpc", "scheduleSlot", "selectionQpc")
        if (any(saved.get(key) != source_frame[key] for key in keys)
                or hashlib.sha256(raw_pack.frame_bytes(index.parent / source_frame["file"])).hexdigest() != saved.get("sha256")):
            raise ValueError("An existing export frame disagrees with its native capture.")
    layers = [("01-multiply", "multiply", "exr"), ("02-add", "add", "exr")]
    if report.get("coverageWritten", True):
        layers.append(("coverage", "coverage", "png"))
    for folder, prefix, ext in layers:
        expected = {f"{prefix}_{i + 1:06}.{ext}" for i in range(len(frames))}
        actual = {p.name for p in (destination / folder).glob(f"*.{ext}") if p.is_file() and p.stat().st_size > 0}
        if actual != expected:
            raise ValueError(f"Existing image sequence is missing or has unexpected files: {folder}")
    importer = report.get("importer", DEFAULT_IMPORTER)
    if importer not in (DEFAULT_IMPORTER, "导入蓝扇序列.jsx"):
        raise ValueError("Unexpected importer filename in the existing export.")
    fps = integer(report, "outputFps", 1, 99)
    times, timing_fields = preview_metadata(record, frames, frequency, fps)
    report.update(timing_fields)
    updated = preview_files(report, times, importer)
    originals = {name: (destination / name).read_bytes() for name in updated}
    if originals["sequence.json"] != existing or sha256_file(index) != index_hash:
        raise ValueError("The export metadata or native index changed during verification.")
    backup.mkdir(parents=True, exist_ok=False)
    for name, payload in originals.items():
        (backup / name).write_bytes(payload)
    with TemporaryDirectory(prefix=".fanop-timing-", dir=destination) as staging:
        staging = Path(staging)
        for name, payload in updated.items():
            (staging / name).write_bytes(payload)
        replaced = []
        try:
            for name in updated:
                if (destination / name).read_bytes() != originals[name]:
                    raise ValueError(f"The existing preview changed during refresh: {name}")
                os.replace(staging / name, destination / name)
                replaced.append(name)
        except (OSError, ValueError):
            for name in reversed(replaced):
                (staging / name).write_bytes(originals[name])
                os.replace(staging / name, destination / name)
            raise
    return report


def sha256_file(path):
    with path.open("rb") as stream:
        return hashlib.file_digest(stream, "sha256").hexdigest()


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("index", type=Path)
    parser.add_argument("output", type=Path)
    parser.add_argument("--fps", type=int, default=60)
    parser.add_argument("--whole-cycle", action="store_true", help="Export one complete effect between measured neutral frames.")
    args = parser.parse_args()
    result = export(args.index, args.output, args.fps, args.whole_cycle)
    print(f"{result['width']} x {result['height']}, {len(result['sourceFrames'])} frames saved in each pass, "
          f"{len(result['timelineSourceIndices'])} preview ticks at {args.fps} fps")
