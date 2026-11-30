"""Review native timed samples on a common background without creating any AE media."""

import hashlib
import json
import math
from pathlib import Path
from tempfile import TemporaryDirectory

import numpy as np
from PIL import Image, ImageDraw

from pack_fan_operations import (EDGE, cycle_bounds, decode_samples, preview_metadata,
                                 read_tiles, require_visible_target, target_draws)


SCRUB_SIZE = (192, 108)
SCRUB_COLUMNS, SCRUB_ROWS = 6, 6
PLATE = np.float32(0.18)


def display_codes(linear):
    linear = np.maximum(linear, 0)
    linear = linear / (1 + linear)
    srgb = np.where(linear <= 0.0031308, linear * 12.92, 1.055 * linear ** (1 / 2.4) - 0.055)
    return np.rint(srgb * 255).astype(np.uint8)


def active_thumbnail(tile_x, tile_y, valid, emission, gain, bounds):
    # Reconstruct one channel at a time from the sparse tile data already in memory.
    # Keep a small tight-cropped image until the common crop for the full take is known.
    tx, ty = int(tile_x.min()), int(tile_y.min())
    tw, th = int(tile_x.max()) - tx + 1, int(tile_y.max()) - ty + 1
    dense = np.empty((th * EDGE, tw * EDGE), dtype=np.float32)
    blocks = dense.reshape(th, EDGE, tw, EDGE).swapaxes(1, 2)
    samples = np.full(valid.shape, PLATE, dtype=np.float32)
    x0, y0, x1, y1 = bounds
    scale = min(244 / (x1 - x0), 132 / (y1 - y0))
    size = max(1, round((x1 - x0) * scale)), max(1, round((y1 - y0) * scale))
    channels = []
    for c in range(3):
        dense.fill(PLATE)
        samples[valid] = PLATE * gain[..., c] + emission[..., c]
        blocks[tile_y - ty, tile_x - tx] = samples
        crop = dense[y0 - ty * EDGE:y1 - ty * EDGE, x0 - tx * EDGE:x1 - tx * EDGE]
        image = Image.fromarray(crop).resize(size, Image.Resampling.BOX if scale < 1 else Image.Resampling.NEAREST)
        channels.append(display_codes(np.asarray(image)))
    return Image.fromarray(np.stack(channels, axis=-1))


def frame_stats(path, frame, width, height):
    tiles, digest = read_tiles(path, frame, width, height)
    if not len(tiles):
        return 0.0, 0, None, digest, None
    tiles_x = math.ceil(width / EDGE)
    tile_y, tile_x = np.divmod(tiles["id"].astype(np.int32), tiles_x)
    axis = np.arange(EDGE, dtype=np.int32)
    valid_x = (tile_x[:, None] * EDGE + axis) < width
    valid_y = (tile_y[:, None] * EDGE + axis) < height
    valid = valid_y[:, :, None] & valid_x[:, None, :]
    # Exclude right/bottom padding from both brightness and support measurements.
    values = tiles["samples"][valid]
    emission, gain, transmission = decode_samples(values, path)
    support = (np.any(emission != 0, axis=-1) | np.any(gain != 1, axis=-1) | (transmission != 1))
    visible = int(np.count_nonzero(support))
    if not visible:
        return 0.0, 0, None, digest, None
    active = np.zeros_like(valid)
    active[valid] = support
    x_tiles, x = np.nonzero(active.any(axis=1))
    y_tiles, y = np.nonzero(active.any(axis=2))
    x += tile_x[x_tiles] * EDGE
    y += tile_y[y_tiles] * EDGE
    bounds = [int(x.min()), int(y.min()), int(x.max()) + 1, int(y.max()) + 1]
    # Sum emitted light in linear units. Coverage-only ties prefer the larger active area.
    positive = np.maximum(emission, 0)
    totals = positive.sum(axis=0, dtype=np.float64)
    brightness = float(totals @ [0.2126, 0.7152, 0.0722])
    image = active_thumbnail(tile_x, tile_y, valid, emission, gain, bounds)
    return brightness, visible, bounds, digest, image


def combined_crop(bounds, width, height):
    x0, y0 = min(b[0] for b in bounds), min(b[1] for b in bounds)
    x1, y1 = max(b[2] for b in bounds), max(b[3] for b in bounds)
    padding = max(3, math.ceil(max(x1 - x0, y1 - y0) * 0.05))
    return max(0, x0 - padding), max(0, y0 - padding), min(width, x1 + padding), min(height, y1 + padding)


def thumbnail(image, bounds, crop, size):
    x0, y0, x1, y1 = crop
    ratio = min(size[0] / (x1 - x0), size[1] / (y1 - y0))
    shape = (max(1, round((x1 - x0) * ratio)), max(1, round((y1 - y0) * ratio)))
    result = Image.new("RGB", size, "#19202a")
    left, top = (size[0] - shape[0]) // 2, (size[1] - shape[1]) // 2
    background = int(display_codes(PLATE))
    result.paste((background,) * 3, (left, top, left + shape[0], top + shape[1]))
    if image is not None:
        x, y, right, bottom = bounds
        lo_x, lo_y = round((x - x0) * ratio), round((y - y0) * ratio)
        hi_x = max(lo_x + 1, round((right - x0) * ratio))
        hi_y = max(lo_y + 1, round((bottom - y0) * ratio))
        result.paste(image.resize((hi_x - lo_x, hi_y - lo_y), Image.Resampling.BOX), (left + lo_x, top + lo_y))
    return result


def write_sheet(images, report, crop, path):
    rows = report["frames"]
    labels = {}
    for i, label in [(0, "RAW START"), (len(rows) - 1, "RAW END"),
                     (report["firstActive"], "ONSET"), (report["brightest"], "BRIGHTEST"),
                     (report["lastActive"], "LAST VISIBLE"),
                     (report["suggestedFirst"], "IN"), (report["suggestedLast"], "OUT")]:
        labels.setdefault(i, []).append(label)
    start, end = report["firstActive"], report["lastActive"]
    indices = sorted(set(labels) | {int(i) for i in np.linspace(start, end, min(9, end - start + 1))})
    report["previewIndices"] = indices
    cell_w, cell_h, picture_h = 250, 178, 132
    columns = min(4, len(indices))
    sheet = Image.new("RGB", (columns * cell_w, math.ceil(len(indices) / columns) * cell_h), "#19202a")
    draw = ImageDraw.Draw(sheet)
    for pos, i in enumerate(indices):
        x, y = pos % columns * cell_w, pos // columns * cell_h
        image = thumbnail(images[i], rows[i]["bounds"], crop, (cell_w - 12, picture_h))
        sheet.paste(image, (x + (cell_w - image.width) // 2, y + (picture_h - image.height) // 2 + 4))
        draw.text((x + 6, y + picture_h + 6), f"#{i}   {rows[i]['seconds']:.3f} s", fill="white")
        draw.text((x + 6, y + picture_h + 22), "   ".join(labels.get(i, [])), fill="#9ad9f4")
    sheet.save(path)


def publish_png(staged, destination, label):
    digest = hashlib.sha256(staged.read_bytes()).hexdigest()
    output = destination.with_name(f"{destination.stem}-{label}-{digest[:16]}.png")
    if output.exists():
        if hashlib.sha256(output.read_bytes()).hexdigest() != digest:
            raise FileExistsError(output)
    else:
        staged.rename(output)
    return output.name


def review(index, destination, inspect_index, *, fan):
    index = Path(index).resolve(strict=True)
    destination = Path(destination).absolute()
    if destination.suffix.lower() != ".json" or destination.resolve() == index:
        raise ValueError("请为预览清单指定单独的 .json 文件。")
    record, frequency, index_hash = inspect_index(index)
    if record.get("samplingMode") != "paced_qpc":
        raise ValueError("预览需要带原始采样时间的录制。")
    if destination.exists():
        old = json.loads(destination.read_bytes())
        if old.get("schema") != "native-operation-review-v1" or old.get("nativeIndexSha256") != index_hash:
            raise FileExistsError(f"该预览文件名已用于其他录制。{destination}")
    frames = record["frames"]
    require_visible_target(frames)
    w, h = record["fullTargetWidth"], record["fullTargetHeight"]
    times, timing = preview_metadata(record, frames, frequency, 60)
    rows, images = [], []
    for frame, seconds in zip(frames, times):
        brightness, visible, bounds, digest, image = frame_stats(index.parent / frame["file"], frame, w, h)
        images.append(image)
        if visible and not target_draws(frame):
            raise ValueError("预览中的可见帧缺少目标特效识别记录。")
        rows.append({"index": frame["index"], "seconds": seconds, "present": frame["present"], "qpc": frame["qpc"],
                     "scheduleSlot": frame["scheduleSlot"], "brightness": brightness, "supportPixels": visible,
                     "bounds": bounds, "sha256": digest})
    active = [row for row in rows if row["supportPixels"]]
    if not active:
        raise ValueError("录制范围内没有目标特效的可见像素，请在特效出现时重录。")
    onset, offset = active[0]["index"], active[-1]["index"]
    first, last = 0, len(rows) - 1
    reason = "保留本次录制的全部原始帧。"
    if fan:
        try:
            first, last = cycle_bounds(frames, first_only=record.get("autoStart") is True)
            reason = "已找到蓝扇前后都有空帧的完整一轮。"
        except ValueError:
            if record.get("autoStart"):
                # Stay with the first trigger even if a subsequent cast is fully bracketed.
                seen_pixels = False
                for i, frame in enumerate(frames[1:], 1):
                    if not frame["tileCount"] and (seen_pixels or (i > 1 and not target_draws(frame))):
                        last = i
                        break
                    seen_pixels |= bool(frame["tileCount"])
                reason = "首次自动触发未录到完整蓝扇，建议范围仅覆盖首次触发片段，请逐帧确认首尾。"
            else:
                reason = "本次只录到部分蓝扇，保留全部原始帧，可调整首尾。"
    brightest = max(active, key=lambda row: (row["brightness"], row["supportPixels"]))["index"]
    crop = combined_crop([row["bounds"] for row in active], w, h)
    report = dict(schema="native-operation-review-v1", version=1, nativeIndexSha256=index_hash,
                  sourceCount=len(rows), suggestedFirst=first, suggestedLast=last, firstActive=onset, lastActive=offset,
                  brightest=brightest, selectionReason=reason, durationSeconds=len(timing["timelineSourceIndices"]) / 60,
                  previewCropXYXYExclusive=crop, qpcFrequency=frequency, frames=rows,
                  scrubSheets=[], scrubColumns=SCRUB_COLUMNS, scrubRows=SCRUB_ROWS,
                  scrubCellWidth=SCRUB_SIZE[0], scrubCellHeight=SCRUB_SIZE[1])
    destination.parent.mkdir(parents=True, exist_ok=True)
    with TemporaryDirectory(dir=destination.parent, prefix=".operation-review-") as work:
        sheet = Path(work) / "sheet.png"
        write_sheet(images, report, crop, sheet)
        if hashlib.sha256(index.read_bytes()).hexdigest() != index_hash:
            raise ValueError("原始录制清单在预览期间发生变化，请重试。")
        report["previewFile"] = publish_png(sheet, destination, "overview")
        per_page = SCRUB_COLUMNS * SCRUB_ROWS
        for start in range(0, len(rows), per_page):
            atlas = Image.new("RGB", (SCRUB_COLUMNS * SCRUB_SIZE[0], SCRUB_ROWS * SCRUB_SIZE[1]), "#19202a")
            for cell, row in enumerate(rows[start:start + per_page]):
                picture = thumbnail(images[row["index"]], row["bounds"], crop, SCRUB_SIZE)
                atlas.paste(picture, (cell % SCRUB_COLUMNS * SCRUB_SIZE[0], cell // SCRUB_COLUMNS * SCRUB_SIZE[1]))
            atlas.save(sheet)
            report["scrubSheets"].append(publish_png(sheet, destination, f"scrub-{start // per_page + 1}"))
        manifest = Path(work) / "manifest.json"
        manifest.write_text(json.dumps(report, ensure_ascii=False, allow_nan=False) + "\n", encoding="utf-8")
        manifest.replace(destination)
    return report


def verify_review(path, index_digest, selected_frames):
    if path is None:
        return
    approved = json.loads(Path(path).read_bytes())
    if (approved.get("schema") != "native-operation-review-v1" or approved.get("version") != 1
            or approved.get("nativeIndexSha256") != index_digest):
        raise ValueError("预览清单与原始录制不匹配，请重新生成预览。")
    rows = approved.get("frames")
    if not isinstance(rows, list) or len(rows) != approved.get("sourceCount"):
        raise ValueError("预览清单中的帧记录不完整。")
    for frame in selected_frames:
        i = frame["index"]
        if i >= len(rows) or rows[i].get("index") != i or rows[i].get("sha256") != frame["sha256"]:
            raise ValueError(f"原始第 {i} 帧与已确认的预览不一致，请重新查看。")
