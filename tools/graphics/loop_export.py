"""A lasting effect as a video that can go on for ever (0.9).

Effects that stay (ground marks, head markers, arena mechanisms) repeat, but a recording never holds
two equal frames: their textures scroll at different speeds. So a loop is a stretch [start, end) whose
two ends look nearly alike, and its last quarter second fades into what comes before its start:

    play 0 .. end-1, then start .. end-1 again and again

picture = background * Multiply + Add  is linear in the layers, so fading each layer fades the picture:
nothing gets darker or brighter on the way.

Everything is made from the raw recording into a folder of its own inside the export; the take itself
is only read. Frames are counted on the export's own time line (what the videos show), end is exclusive.
"""
import json
from pathlib import Path
import shutil
import sys
from tempfile import TemporaryDirectory
import time

import numpy as np
from PIL import Image

import frame_threads
import recording_name
import video_layers

SCHEMA = "effect-loop/1"
RECORD = "loop.json"
IMPORTER = "导入循环特效.jsx"
FADE_SECONDS = 0.25      # the user compared this one with a plain cut, 2026-12-25
COMP_SECONDS = 60        # how long the composition is made; the layers can be drawn out in it
SHORTEST_SECONDS = 0.5
MOST = 3
WHOLE, REPEAT = "起势加循环", "循环段"

BACKGROUND = 0.25
BUDGET = 512 << 20       # for the shrunken pictures find_loops() compares
ANSWER = "loops.json"
SHEET_COLUMNS, SHEET_ROWS, LONGEST = 12, 12, 256     # the small pictures the panel plays a loop from


# ---- where to join ----------------------------------------------------------------------------------

def find(difference, strength, fps, most=MOST):
    """The best loops, first the one to take, from tables over the frames of the time line.

    difference: how far any two frames are apart; strength: how far each is from nothing at all.
    A true loop shows as a valley: that length fits better than those a little shorter or longer. Two
    frames being alike only because they are close in time makes no valley, and neither does an effect
    that grows, or ends.
    """
    difference, strength = np.asarray(difference), np.asarray(strength)
    n, fade, after = len(strength), round(FADE_SECONDS * fps), max(1, round(fps / 30))
    near, shortest = max(2, round(fps / 10)), round(SHORTEST_SECONDS * fps)
    window = fade + after + 1
    if n < shortest + window + near or not strength.max() > 0:
        return []
    there = np.nonzero(strength >= 0.1 * strength.max())[0]
    begun, gone = int(there[0]), int(there[-1]) + 1
    moves = np.array([difference[t, t + 1] for t in range(n - 1)])
    ended = gone < n
    # An effect that ends must be joined while it is in full view, not from its rise to its fall.
    in_view = strength >= (0.5 * np.median(strength[begun:gone]) if ended else 0)
    best = {}
    for length in range(max(1, shortest - near), n - window + 1):
        apart = np.concatenate(([0.0], np.cumsum(np.diagonal(difference, length), dtype=np.float64)))
        apart = (apart[window:] - apart[:-window]) / window   # over the fade and a little beyond: ghosts and the join
        starts = np.arange(len(apart)) + fade
        usable = (starts >= begun + fade) & (starts + length <= gone) & in_view[starts] & in_view[starts + length - 1]
        if usable.any():
            # What repeats has to hold the effect, not the emptiness before or after it.
            peak = np.lib.stride_tricks.sliding_window_view(strength, length).max(-1)[starts]
            usable &= peak >= 0.5 * strength.max()
        if usable.any():
            at = int(np.argmin(np.where(usable, apart, np.inf)))
            start = int(starts[at])
            usual = max(float(np.median(moves[start - fade:start + length])), 0.05)
            best[length] = float(apart[at]), start, float(apart[at]) / usual
    valleys = [length for length in best if length >= shortest and length - near in best and length + near in best and
               best[length][0] <= min(best[other][0] for other in range(length - near, length + near + 1) if other in best)]
    found = []
    for length in valleys:
        apart, start, ratio = best[length]
        # Someone looking for the join sees no more than the effect's own movement, a little more, or a lot more.
        quality = "close" if ratio <= 1 else "slight" if ratio <= 2.5 else "visible" if ratio <= 10 else None
        if quality is None or ended and quality != "close":
            continue
        found.append({"start": start, "end": start + length, "seconds": round(length / fps, 2), "quality": quality,
                      "difference": round(apart, 2), "ratio": round(ratio, 2)})
    # Among those nobody can tell from the movement itself, the longest repeats least.
    found.sort(key=lambda at: (0, at["start"] - at["end"]) if at["quality"] == "close" else (1, at["ratio"]))
    chosen = []
    for at in found:
        length = at["end"] - at["start"]
        if all(abs(length - (other["end"] - other["start"])) > near for other in chosen):
            chosen.append(at)
    return chosen[:most]


def ends(strength):
    """Whether the effect is gone before the recording is."""
    strength = np.asarray(strength)
    return not strength.max() > 0 or strength[-1] < 0.1 * strength.max()


def compare(folder, frames, w, h, progress=None):
    """(how far any two frames are apart, how far each is from nothing), 0-255, on a dark gray; and the
    shrunken pictures that says it from: (tiles, what they add to the gray, cells of a tile)."""
    from pack_fan_operations import EDGE, decode_tiles
    tiles = max(1, max(f["tileCount"] for f in frames))
    # 4 pixels to a cell; 8 when a long recording of a large effect would take too much memory.
    cell = 4 if len(frames) * tiles * 2 * (EDGE // 4) ** 2 * 3 * 4 <= BUDGET else 8
    side = EDGE // cell

    def shrink(frame):
        if not frame["tileCount"]:
            return np.zeros(0, np.int64), np.zeros((0, side, side, 3), np.float32)
        ids, emission, gain, _, _ = decode_tiles(folder / frame["file"], frame, w, h)
        shown = np.clip(BACKGROUND * gain + np.asarray(emission, np.float32), 0, 1) - BACKGROUND
        return ids.astype(np.int64), shown.reshape(len(ids), side, cell, side, cell, 3).mean((2, 4))

    rows = []
    for row in frame_threads.in_order(shrink, frames, frame_threads.workers(6 * max(f["bytes"] for f in frames))):
        rows.append(row)
        if progress:
            progress("find", len(rows), len(frames))
    used = np.unique(np.concatenate([ids for ids, _ in rows]))
    if not len(used):
        return np.zeros((len(frames), len(frames))), np.zeros(len(frames)), (used, np.zeros((len(frames), 0, side, side, 3), np.float32), side)
    table = np.zeros((len(frames), len(used), side, side, 3), np.float32)
    for i, (ids, values) in enumerate(rows):
        table[i, np.searchsorted(used, ids)] = values
        rows[i] = None
    flat = table.reshape(len(frames), -1)
    square = np.einsum("ij,ij->i", flat, flat)
    apart = square[:, None] + square[None] - 2 * (flat @ flat.T)
    return (np.sqrt(np.maximum(apart, 0) / flat.shape[1]) * 255, np.sqrt(square / flat.shape[1]) * 255, (used, table, side))


def write_sheets(folder, shrunken, w, h):
    """The frames as small pictures on the gray, cut to where the effect is, many to a sheet."""
    from pack_fan_operations import EDGE
    used, table, side = shrunken
    across = -(-w // EDGE)
    seen = np.abs(table).max((0, 2, 3, 4)) > 1 / 255 if len(used) else np.zeros(0, bool)
    if not seen.any():
        return None
    used, table = used[seen], table[:, seen]
    y, x = used // across, used % across
    top, left, rows, columns = y.min(), x.min(), y.max() - y.min() + 1, x.max() - x.min() + 1
    # The last tiles can reach out of the picture.
    size = min(columns * EDGE, w - left * EDGE), min(rows * EDGE, h - top * EDGE)
    inside = -(-size[1] * side // EDGE), -(-size[0] * side // EDGE)
    scale = min(1, LONGEST / max(inside))
    cell_w, cell_h = max(1, round(inside[1] * scale)), max(1, round(inside[0] * scale))
    folder = Path(folder)
    folder.mkdir(parents=True, exist_ok=True)
    names, per_sheet = [], SHEET_COLUMNS * SHEET_ROWS
    for first in range(0, len(table), per_sheet):
        sheet = Image.new("RGB", (SHEET_COLUMNS * cell_w, SHEET_ROWS * cell_h), (round(BACKGROUND * 255),) * 3)
        for at, tiles in enumerate(table[first:first + per_sheet]):
            canvas = np.zeros((rows, columns, side, side, 3), np.float32)
            canvas[y - top, x - left] = tiles
            canvas = canvas.swapaxes(1, 2).reshape(rows * side, columns * side, 3)[:inside[0], :inside[1]]
            small = Image.fromarray(np.rint((canvas + BACKGROUND) * 255).clip(0, 255).astype(np.uint8))
            if scale < 1:
                small = small.resize((cell_w, cell_h), Image.Resampling.BOX)
            sheet.paste(small, (at % SHEET_COLUMNS * cell_w, at // SHEET_COLUMNS * cell_h))
        names.append(f"loop-{len(names) + 1}.png")
        sheet.save(folder / names[-1], compress_level=1)
    return {"sheets": names, "columns": SHEET_COLUMNS, "rows": SHEET_ROWS, "width": cell_w, "height": cell_h}


def _take(index, folder):
    """(record, its frames in the export, the export's report); refuses an export of another recording."""
    from export_fan_ae import read_generic_export
    from pack_fan_operations import inspect_index
    index, folder = Path(index).resolve(strict=True), Path(folder).resolve(strict=True)
    report = read_generic_export(folder)
    record, _, digest = inspect_index(index)
    if report.get("nativeIndexSha256") != digest:
        raise ValueError("原始录制记录与导出目录不符。")
    first, last = report["sourceRangeInclusive"]
    frames, timeline = record["frames"][first:last + 1], report["timelineSourceIndices"]
    if len(frames) != len(report["sourceFrames"]) or not timeline or max(timeline) >= len(frames) or min(timeline) < 0:
        raise ValueError("导出目录里的时间记录与原始录制不符。")
    return index, folder, record, frames, report


def find_loops(index, folder, preview=None, progress=None):
    """Where the take in ``folder`` can be joined, or why not; with small pictures of it in ``preview``."""
    index, folder, record, frames, report = _take(index, folder)
    w, h, fps = record["fullTargetWidth"], record["fullTargetHeight"], report["outputFps"]
    difference, strength, shrunken = compare(index.parent, frames, w, h, progress)
    timeline = np.asarray(report["timelineSourceIndices"])
    found = find(difference[np.ix_(timeline, timeline)], strength[timeline], fps)
    for at in found:
        at["fade"] = _fade(at["start"], at["end"], fps)
    answer = {"loops": found, "fps": fps, "timeline": timeline.tolist(),
              "reason": None if found else "ends" if ends(strength[timeline]) else "none"}
    if preview and found:
        answer["preview"] = write_sheets(preview, shrunken, w, h)
    return answer


# ---- the videos -------------------------------------------------------------------------------------

def blend(picture, other, step, steps):
    """Two 16-bit pictures, ``step`` of ``steps`` on the way from the first to the second."""
    a, b = np.frombuffer(picture, "<u2").astype(np.uint32), np.frombuffer(other, "<u2").astype(np.uint32)
    return ((a * (steps - step) + b * step + steps // 2) // steps).astype("<u2").tobytes()


def _fade(start, end, fps):
    return min(round(FADE_SECONDS * fps), start, (end - start) // 2)


def _clear_leftovers(folder):
    """What a run that was stopped half-way (the game closed) has left; one still at work is younger."""
    for path in folder.glob(".loop-*"):
        try:
            if path.is_dir() and time.time() - path.stat().st_mtime > 3600:
                shutil.rmtree(path, ignore_errors=True)
        except OSError:
            pass


def _plan(timeline, start, end, fade):
    """[(frame, the frame it fades into or None, step, how often)] for the time line up to ``end``."""
    length, plan = end - start, []
    for tick in range(end):
        step = tick - (end - fade) + 1
        what = (timeline[tick], timeline[tick - length], step) if step > 0 else (timeline[tick], None, 0)
        if plan and what[1] is None and plan[-1][:3] == what and tick != start:
            plan[-1] = (*what, plan[-1][3] + 1)
        else:
            plan.append((*what, 1))
    return plan


def _own_folder(folder, seconds):
    for number in range(1, 1000):
        target = folder / (f"05-循环_{seconds:.1f}秒" + (f"_{number}" if number > 1 else ""))
        if not target.exists():
            return target
    raise FileExistsError(f"循环文件夹太多：{folder}")


def export_loop(index, folder, start, end, formats=("h264",), ffmpeg_path=None, progress=None):
    """The run-in and the loop as one pair of videos, the loop alone as another, and the AE script."""
    from pack_fan_operations import move_with_retry, video_frame
    index, folder, record, frames, report = _take(index, folder)
    timeline, fps = report["timelineSourceIndices"], report["outputFps"]
    w, h = record["fullTargetWidth"], record["fullTargetHeight"]
    formats = [f for f in video_layers.parse_formats(",".join(formats)) if f in video_layers.VIDEO_FORMATS]
    if not formats:
        raise ValueError("循环只能导出为视频（H.264 或 ProRes）。")
    length = end - start
    if not 0 < start < end <= len(timeline) or length < 0.2 * fps:
        raise ValueError("循环的起点或终点超出范围。")
    ffmpeg, detail = video_layers.find_ffmpeg(ffmpeg_path)
    if ffmpeg is None:
        raise ValueError(f"做循环视频需要 ffmpeg。{detail}")
    fade = _fade(start, end, fps)
    plan, name = _plan(timeline, start, end, fade), recording_name.media_name(report)
    names = {part: f"{name}_{part}" if name else part for part in (WHOLE, REPEAT)}

    def picture(i):
        digest, layers, *_ = video_frame(index.parent / frames[i]["file"], frames[i], w, h, False)
        if digest != report["sourceFrames"][i]["sha256"]:
            raise ValueError("原始数据与导出时的不一致。")
        return layers

    def make(entry):
        i, other, step, _ = entry
        layers = picture(i)
        if other is not None:
            into = picture(other)
            layers = {layer: (blend(layers[layer][0], into[layer][0], step, fade + 1), layers[layer][1]) for layer in layers}
        return layers

    _clear_leftovers(folder)
    with TemporaryDirectory(prefix=".loop-", dir=folder) as work:
        stage = Path(work) / "loop"
        stage.mkdir()
        writers = []
        ready = frame_threads.in_order(make, plan, frame_threads.workers(2 * (5 * max(f["bytes"] for f in frames) + 12 * w * h)))
        try:
            whole = video_layers.LayerVideos(ffmpeg, formats, w, h, fps, stage, names[WHOLE])
            writers.append(whole)
            repeat = video_layers.LayerVideos(ffmpeg, formats, w, h, fps, stage, names[REPEAT])
            writers.append(repeat)
            tick = 0
            for (_, _, _, times), layers in zip(plan, ready, strict=True):
                whole.write_ready(layers, times)
                if tick >= start:
                    repeat.write_ready(layers, times)
                tick += times
                if progress:
                    progress("loop", tick, end)
            videos = {WHOLE: whole.close(end), REPEAT: repeat.close(length)}
        except BaseException:
            for writer in writers:
                writer.abort()
            raise
        finally:
            ready.close()
        made = {"schema": SCHEMA, "start": start, "end": end, "fade": fade, "fps": fps, "seconds": round(length / fps, 2),
                "width": w, "height": h, "formats": formats, "compSeconds": COMP_SECONDS,
                "nativeIndexSha256": report["nativeIndexSha256"],
                "video": videos}
        _write_script(stage, made, name, names)
        target = _own_folder(folder, length / fps)
        move_with_retry(stage, target)
    return {**made, "folder": str(target)}


def _write_script(stage, made, name, names):
    fps, start, end = made["fps"], made["start"], made["end"]
    config = {"width": made["width"], "height": made["height"], "previewFps": fps, "previewFrames": end,
              "duration": end / fps, "times": [], "formats": made["formats"], "exr": None, "name": name,
              "video": {fmt: video_layers.video_paths(fmt, names[WHOLE]) for fmt in made["formats"]}, "exrTemplate": None,
              "loop": {"start": start, "end": end, "seconds": COMP_SECONDS}}
    script = Path(__file__).with_name("generic_sequence_import.jsx").read_text(encoding="utf-8-sig")
    (stage / IMPORTER).write_bytes(script.replace("/*__CAPTURE_CONFIG__*/ null", json.dumps(config, ensure_ascii=False)).encode("utf-8-sig"))
    (stage / RECORD).write_text(json.dumps(made, ensure_ascii=False, indent=2) + "\n", encoding="utf-8")
    (stage / "说明.txt").write_text(
        (f"素材：{name}\n\n" if name else "") +
        f"前 {start / fps:.2f} 秒是起势，之后每 {made['seconds']:.2f} 秒循环一次。\n\n"
        f"After Effects：选「文件 › 脚本 › 运行脚本文件」，运行「{IMPORTER}」。合成里的 multiply 和 add 两层会先放一遍起势，"
        f"再一直循环，往右拖多长都行。合成默认 {COMP_SECONDS} 秒，要更长时先在「合成设置」里改长。\n\n"
        f"其他软件：用 03-video 里名字带「{REPEAT}」的两个视频，复制几份首尾相接。multiply 设为「正片叠底 / 相乘」，"
        "add 放在最上层，设为「相加 / 线性减淡（添加）」。\n"
        f"需要起势时，先放一遍名字带「{WHOLE}」的视频，后面接「{REPEAT}」。\n\n"
        f"声音：这个文件夹里有 04-audio 时，里面有跟着循环一直响的声音，长 {COMP_SECONDS} 秒；要更长时复制一份接在后面。"
        "没有时，AE 会用上一级文件夹里的音效，只在开头放一遍。\n\n"
        "循环接头前有一小段淡化，火花、烟雾这类随机的画面在那里可能有短暂的重影。\n", encoding="utf-8-sig")


# ---- command line -----------------------------------------------------------------------------------

def main_json(args, formats, progress=None):
    if args.find_loops:
        result = find_loops(args.index, args.find_loops, args.loop_preview, progress)
        if args.loop_preview:   # the plugin reads no more than the end of a long output
            args.loop_preview.mkdir(parents=True, exist_ok=True)
            (args.loop_preview / ANSWER).write_text(json.dumps(result), encoding="utf-8")
    else:
        result = export_loop(args.index, args.loop, args.loop_start, args.loop_end, formats, args.ffmpeg, progress)
    json.dump(result, sys.stdout, ensure_ascii=False)
    print()
