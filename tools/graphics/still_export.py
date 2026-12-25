"""One recorded frame as a transparent PNG (0.8.0, S7).

The layers mean  picture = background * Multiply + Add  on display values, the
rule the video export and the AE importer use. A PNG has one opacity for all
three channels, so in general it cannot be exact on every background. For each
pixel this module finds the colour and opacity with the least squared error
over a range of backgrounds the user picks. Inside that range even pure light,
which 1 - mean(Multiply) turns fully transparent, stays visible.
"""
import hashlib
import json
from pathlib import Path
import os
import tempfile

import numpy as np
from PIL import Image

import frame_threads
import recording_name

# Range of background values (0-1, display) each choice is fitted to. The
# default covers the usual dark arena floors (XIVPlan: #40352c on #292929).
BACKINGS = {"dark": (0.05, 0.35), "mid": (0.25, 0.60), "light": (0.60, 1.00)}
FOLDER = "04-still"
SAMPLES = 9
MARGIN = 2
# Effect pixels solved at a time: a full 4K frame stays within a few hundred MiB (S8).
CHUNK = 1 << 18
CHUNK_BYTES = 200 << 20   # what solving one takes, measured


def solve(gain, emission, low, high):
    """(H, W, 3) layers -> premultiplied colour (H, W, 3) and opacity (H, W, 1), both 0-1."""
    colour, opacity = np.zeros(gain.shape, np.float64), np.zeros(gain.shape[:2] + (1,), np.float64)
    active = np.any(gain != 1, axis=-1) | np.any(emission != 0, axis=-1)
    rows, cols = np.nonzero(active)
    chunks = [(rows[start:start + CHUNK], cols[start:start + CHUNK]) for start in range(0, len(rows), CHUNK)]
    solved = frame_threads.in_order(
        lambda at: _solve_pixels(gain[at].astype(np.float64), emission[at].astype(np.float64), low, high),
        chunks, frame_threads.workers(CHUNK_BYTES))
    for at, (c, o) in zip(chunks, solved, strict=True):
        colour[at], opacity[at] = c, o
    return colour, opacity


def _solve_pixels(gain, emission, low, high):
    """The same for (N, 3) pixels with an effect."""
    n = SAMPLES
    b = np.linspace(low, high, n, dtype=np.float64)
    sum_b, sum_bb = float(b.sum()), float((b * b).sum())
    sum_y, sum_by, sum_yy = (np.zeros(gain.shape, np.float64) for _ in range(3))
    for value in b:
        y = np.clip(value * gain + emission, 0, 1)   # what the screen shows
        sum_y += y
        sum_by += value * y
        sum_yy += y * y

    def fit(t):
        """Best colour for transmission t, and its squared error summed over RGB."""
        c = np.clip((sum_y - t * sum_b) / n, 0, 1 - t)
        e = t * t * sum_bb + n * c * c + sum_yy + 2 * t * c * sum_b - 2 * t * sum_by - 2 * c * sum_y
        return c, e.sum(-1, keepdims=True)

    # The error is a convex quadratic in (t, colour) over a convex set, so its
    # minimum over the colour is convex in t: after comparing t with t +- step
    # the best t lies within one step of the winner, and the step can halve.
    best_t = np.full((len(gain), 1), 0.5)
    best_c, best_e = fit(best_t)

    def consider(t, margin=0.0):
        nonlocal best_t, best_c, best_e
        c, e = fit(t)
        better = e < best_e + margin
        best_t, best_c, best_e = (np.where(better, new, old) for new, old in ((t, best_t), (c, best_c), (e, best_e)))

    step = 0.25
    while step > 1 / 2048:
        centre = best_t
        consider(np.clip(centre - step, 0, 1))
        consider(np.clip(centre + step, 0, 1))
        step /= 2
    consider(np.zeros_like(best_t), 1e-9)
    consider(np.ones_like(best_t), 1e-9)   # nothing to show: exactly transparent
    return best_c, 1 - best_t


def quantize(colour, opacity):
    """Premultiplied floats -> straight 8-bit RGBA; invisible pixels carry no colour."""
    alpha = np.rint(np.clip(opacity, 0, 1) * 255)
    straight = np.divide(colour, np.maximum(opacity, 1e-9))
    rgb = np.where(alpha > 0, np.rint(np.clip(straight, 0, 1) * 255), 0)
    return np.concatenate([rgb, alpha], axis=-1).astype(np.uint8)


def shrink(colour, opacity, longest):
    """Resize premultiplied data, so transparent neighbours do not bleed into the edges."""
    h, w = opacity.shape[:2]
    if not longest or max(h, w) <= longest:
        return colour, opacity
    size = max(1, round(w * longest / max(h, w))), max(1, round(h * longest / max(h, w)))
    planes = [np.asarray(Image.fromarray(plane.astype(np.float32)).resize(size, Image.Resampling.LANCZOS))
              for plane in (*np.moveaxis(colour, -1, 0), opacity[..., 0])]
    alpha = np.clip(planes[3], 0, 1)[..., None]
    return np.clip(np.stack(planes[:3], -1), 0, alpha), alpha


def error_on(rgba, gain, emission, value):
    """(mean, 99th percentile) of the worst channel's error on one gray, 0-255, effect pixels only."""
    active = (np.abs(gain - 1).max(-1) > 1 / 1024) | (np.abs(emission).max(-1) > 1 / 1024)
    q = rgba.astype(np.float64) / 255
    shown = value * (1 - q[..., 3:]) + q[..., :3] * q[..., 3:]
    error = np.abs(shown - np.clip(value * gain.astype(np.float64) + emission, 0, 1)).max(-1)[active] * 255
    return (float(error.mean()), float(np.percentile(error, 99))) if error.size else (0.0, 0.0)


def publish(image, folder, stem):
    """Write once: the same picture again reuses its file, another one never replaces it.

    The file appears by a hard link, which fails instead of replacing a name that
    another export took in the meantime (S8); the temporary name is unique."""
    folder.mkdir(parents=True, exist_ok=True)
    handle, name = tempfile.mkstemp(prefix=f".{stem}.", suffix=".partial", dir=folder)
    os.close(handle)
    temp = Path(name)
    try:
        image.save(temp, format="PNG", optimize=True)
        digest = hashlib.sha256(temp.read_bytes()).hexdigest()
        for number in range(1, 1000):
            target = folder / (f"{stem}.png" if number == 1 else f"{stem}_{number}.png")
            try:
                os.link(temp, target)
                return target
            except FileExistsError:
                pass
            if hashlib.sha256(target.read_bytes()).hexdigest() == digest:
                return target
        raise FileExistsError(f"同名静态图太多：{folder}")
    finally:
        temp.unlink(missing_ok=True)


def render_still(index, frame_index, backing="dark", longest=0):
    """(image, what it is and how close it gets) of one raw frame; writes nothing."""
    from pack_fan_operations import decode_frame, inspect_index
    index = Path(index).resolve(strict=True)
    if backing not in BACKINGS:
        raise ValueError(f"未知的底色选项：{backing}")
    if longest and not 16 <= longest <= 4096:
        raise ValueError("静态图尺寸超出范围。")
    record, _, _ = inspect_index(index)
    frames = record["frames"]
    if not 0 <= frame_index < len(frames):
        raise ValueError(f"这次录制没有第 {frame_index} 帧。")
    frame = frames[frame_index]
    emission, gain, _, _ = decode_frame(index.parent / frame["file"], frame, record["fullTargetWidth"], record["fullTargetHeight"])
    active = np.any(gain != 1, axis=-1) | np.any(emission != 0, axis=-1)
    if not active.any():
        raise ValueError(f"第 {frame_index} 帧没有特效，请换一帧。")
    ys, xs = np.nonzero(active.any(1))[0], np.nonzero(active.any(0))[0]
    y0, y1 = max(0, ys[0] - MARGIN), min(active.shape[0], ys[-1] + 1 + MARGIN)
    x0, x1 = max(0, xs[0] - MARGIN), min(active.shape[1], xs[-1] + 1 + MARGIN)
    gain, emission = gain[y0:y1, x0:x1], emission[y0:y1, x0:x1]
    low, high = BACKINGS[backing]
    colour, opacity = solve(gain, emission, low, high)
    full = quantize(colour, opacity)
    if not full[..., 3].any():
        raise ValueError(f"第 {frame_index} 帧在所选底色上看不见，请换一帧或换底色。")
    gray = (low + high) / 2
    mean, p99 = error_on(full, gain, emission, gray)
    small = quantize(*shrink(colour, opacity, longest))
    if not small[..., 3].any():   # a faint, sparse effect can vanish when shrunk (S8)
        raise ValueError(f"第 {frame_index} 帧缩小后看不见了，请选更大的尺寸或换一帧。")
    image = Image.fromarray(small, "RGBA")
    return image, {"frame": frame_index, "width": image.width, "height": image.height,
            "backing": backing, "meanError": round(mean, 2), "p99Error": round(p99, 1),
            # The errors are at full size, on the middle gray of the backing range (S8).
            "errorGray": round(gray * 255), "errorPercentile": 99,
            # The recording was smaller than the size asked for: never enlarged.
            "smallerThanAsked": bool(longest and max(x1 - x0, y1 - y0) < longest),
            "shrunk": bool(longest and max(x1 - x0, y1 - y0) > longest)}


def export_still(index, frame_index, folder, backing="dark", longest=0):
    report = _report(folder)
    if report.get("nativeIndexSha256") not in (None, _sha(index)):
        raise ValueError("原始录制记录与导出目录不符。")
    image, info = render_still(index, frame_index, backing, longest)
    # S9: a named recording's stills carry its name.
    name = recording_name.media_name(report)
    stem = (f"{name}_" if name else "still_") + f"{frame_index:04}_{backing}" + (f"_{longest}" if info["shrunk"] else "")
    target = publish(image, Path(folder) / FOLDER, stem)
    return {"file": str(target), **info, "bytes": target.stat().st_size}


def _report(folder):
    try:
        report = json.loads((Path(folder) / "sequence.json").read_bytes())
    except (OSError, ValueError):
        return {}
    return report if isinstance(report, dict) else {}


def _sha(index):
    return hashlib.sha256(Path(index).read_bytes()).hexdigest()


def preview_name(name):
    return name + recording_name.PREVIEW_SUFFIX if name else recording_name.PREVIEW_SUFFIX.lstrip("_")


def write_preview(index, frame_index, folder, name, backing="dark"):
    """The export's preview picture at recorded size (S9); returns its manifest entry."""
    from pack_fan_operations import move_with_retry
    image, info = render_still(index, frame_index, backing)
    target = Path(folder) / preview_name(name)
    handle, temp = tempfile.mkstemp(prefix=".preview.", suffix=".partial", dir=folder)
    os.close(handle)
    try:
        image.save(temp, format="PNG", optimize=True)
        move_with_retry(temp, target, replace=True)   # generated from the raw data: replacing it loses nothing
    finally:
        Path(temp).unlink(missing_ok=True)
    return {"file": target.name, **info}


def replace_preview(index, frame_index, folder, backing="dark"):
    """Another frame as the preview of an existing export."""
    from pack_fan_operations import write_manifest
    folder = Path(folder).resolve(strict=True)
    report = _report(folder)
    if report.get("nativeIndexSha256") != _sha(index):
        raise ValueError("原始录制记录与导出目录不符。")
    target = folder / preview_name(recording_name.media_name(report))
    previous = target.read_bytes() if target.is_file() else None
    entry = write_preview(index, frame_index, folder, recording_name.media_name(report), backing)
    try:
        # Rendering took a moment: add the picture to the manifest as it is now (S9b).
        report = _report(folder)
        if report.get("nativeIndexSha256") != _sha(index):
            raise ValueError("导出目录在更换预览图期间发生了变化。")
        report["preview"] = {**entry, "chosen": True}
        report.pop("previewSkipped", None)
        write_manifest(folder, report)
    except BaseException:
        # The picture and its entry change together or not at all.
        if previous is None:
            target.unlink(missing_ok=True)
        else:
            target.write_bytes(previous)
        raise
    return {**entry, "file": str(folder / entry["file"])}


def main_json(args):
    if args.still_preview:
        result = replace_preview(args.index, args.still_frame, args.still, args.still_backing)
    else:
        result = export_still(args.index, args.still_frame, args.still, args.still_backing, args.still_size)
    print(json.dumps(result, ensure_ascii=False))
