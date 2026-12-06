"""Compare recorded layers with same-frame game RT0 references (0.8.0-dev, stage 2, step S1).

The recorder exports, per frame, a Multiply (gain) and an Add (emission) layer.
Their contract is  scene = background * Multiply + Add  in linear scene RGB,
before the game's post-processing. A same-frame reference holds the game's RT0
before and after a span of drawing. This tool recomposes `before * gain +
emission`, compares it with `after` pixel by pixel and reports *where* they
disagree. It does not guess *why*: a cause is only named when there is
independent evidence for it (see `cause_hints`); otherwise it says 原因待定.

Two kinds of reference, each optional per frame:

  interval  before the first and after the last *selected* draw of the frame.
            Checks that the selected draws are recomposed correctly. Anything
            drawn before the first or after the last selected draw is outside
            it (head/tail blind spot). A frame without selected draws has none.
  stage     before and after an independently verified effect-stage boundary.
            Only this one can show that something outside the selection was
            missed. Without it the report lists the blind spots explicitly.
            The recorder's experimental rule C window (`:ref-stage`, .fanstage:
            first..last blended draw into the full-size RGBA16F target) is an
            observation window, not proof that the whole effect is recorded:
            it also holds scene draws that blend into the same target.

Optional empty-scene control (`--empty`): a take with the same reference mode
and the same camera position in which no selected draw happened. Pixels that
change there too are labelled 空场也变化; this is only used when the control
take is confirmed (no selected draw in any frame, same target size). Without a
confirmed control a difference stays 原因待定.

Pixel classes (location only):
  missing   the game changed the pixel, the layers leave it untouched   (未录到的变化)
  extra     the layers change the pixel, the game left it untouched     (图层多出的改动)
  mismatch  both change it, by different amounts                       (数值不一致)

Input: a recording index whose take asked for the reference (`--index`, reads
.fanop/.fanref files or the .fanpack archive), or a directory of
frame-NNNNNN.npz files (`--npz-dir`, see `load_npz`). Every reported frame
keeps the recording's frame index and Present number. A frame whose
reference was dropped (queue limit, disk reserve, ...) is "reference missing"
with the recorder's reason, a frame without selected draws "no reference",
and a frame whose target changed "not comparable"; all three are counted
apart from compared frames.

    python -X utf8 compare_reference.py --index X.json --out REPORT_DIR [--focus 45,46]
    python -X utf8 compare_reference.py --npz-dir DIR --out REPORT_DIR
"""
import argparse
from dataclasses import dataclass, field
import json
from pathlib import Path
import sys

import numpy as np

CLASSES = ("missing", "extra", "mismatch")
CLASS_ZH = {"missing": "未录到的变化", "extra": "图层多出的改动", "mismatch": "数值不一致"}
KIND_ZH = {"interval": "选中区间", "stage": "特效阶段"}


@dataclass
class FrameInput:
    index: int
    gain: np.ndarray                     # (H, W, 3) Multiply layer, linear
    emission: np.ndarray                 # (H, W, 3) Add layer, linear
    interval: tuple | None = None        # (before, after) game RT0, None = no selected draw this frame
    stage: tuple | None = None           # (before, after) at an independent stage boundary, optional
    comparable: bool = True              # False: the references are not from one valid target
    reason: str = ""                     # why not comparable
    affine_mismatch: bool = False        # recorder's gray-plate check disagreed this frame
    exported: tuple | None = None        # (gain, emission) as decoded from the exported files, optional
    present: int | None = None           # the recording's Present number, for tracing
    missing: str = ""                    # the reference was dropped: the recorder's reason
    stage_note: str = ""                 # why there is no stage window this frame (recorder status/reason)


@dataclass
class Tolerance:
    absolute: float = 1.0 / 512          # linear units
    relative: float = 1.0 / 256          # of the larger magnitude (half floats keep ~11 bits)
    layer: float = 1.0 / 1024            # a layer pixel counts as active beyond this


def recompose(before, gain, emission):
    return before * gain + emission


def _limit(a, b, tol):
    return tol.absolute + tol.relative * np.maximum(np.abs(a), np.abs(b)).max(axis=-1)


def classify(before, after, gain, emission, tol=Tolerance()):
    """Per-pixel classes and the absolute error (max over RGB)."""
    recomposed = recompose(before, gain, emission)
    error = np.abs(after - recomposed).max(axis=-1)
    bad = error > _limit(after, recomposed, tol)
    changed = np.abs(after - before).max(axis=-1) > _limit(after, before, tol)
    active = np.maximum(np.abs(gain - 1).max(axis=-1), np.abs(emission).max(axis=-1)) > tol.layer
    masks = {"missing": bad & ~active, "extra": bad & active & ~changed, "mismatch": bad & active & changed}
    return masks, error, active, recomposed


def _shift(mask, dy, dx):
    out = np.zeros_like(mask)
    h, w = mask.shape
    out[max(dy, 0):h + min(dy, 0), max(dx, 0):w + min(dx, 0)] = mask[max(-dy, 0):h + min(-dy, 0), max(-dx, 0):w + min(-dx, 0)]
    return out


def dilate(mask, r):
    out = mask.copy()
    for dy in range(-r, r + 1):
        for dx in range(-r, r + 1):
            out |= _shift(mask, dy, dx)
    return out


def erode(mask, r):
    return ~dilate(~mask, r)


def regions(active, band=2):
    """Inside the recorded effect, the contour band around it, and everything else."""
    ring = dilate(active, band) & ~erode(active, band)
    inside = active & ~ring
    return {"inside": inside, "contour": ring, "outside": ~(inside | ring)}


def bbox(mask):
    ys, xs = np.nonzero(mask)
    return None if not len(ys) else [int(xs.min()), int(ys.min()), int(xs.max()) + 1, int(ys.max()) + 1]


def _summary(masks, error, active):
    zones = regions(active)
    bad = masks["missing"] | masks["extra"] | masks["mismatch"]
    return {
        "badPixels": int(bad.sum()),
        "maxError": float(error.max()) if error.size else 0.0,
        "classes": {name: {"pixels": int(m.sum()), "bbox": bbox(m),
                           "maxError": float(error[m].max()) if m.any() else 0.0} for name, m in masks.items()},
        "regions": {zone: {"pixels": int(z.sum()), "badPixels": int((bad & z).sum()),
                           "maxError": float(error[bad & z].max()) if (bad & z).any() else 0.0}
                    for zone, z in zones.items()},
    }


def compare_frame(frame: FrameInput, tol=Tolerance()):
    row = {"index": frame.index, "present": frame.present, "references": {}, "affineMismatch": frame.affine_mismatch}
    if not frame.comparable:
        row.update(status="incomparable", reason=frame.reason or "参考画面不是来自同一有效目标", verdict="不可比")
        return row
    for kind in ("interval", "stage"):
        pair = getattr(frame, kind)
        if pair is None:
            continue
        before, after = pair
        masks, error, active, _ = classify(before, after, frame.gain, frame.emission, tol)
        result = _summary(masks, error, active)
        if frame.exported is not None and result["badPixels"] == 0:
            emasks, eerror, eactive, _ = classify(before, after, *frame.exported, tol)
            exported = _summary(emasks, eerror, eactive)
            result["exported"] = exported
        row["references"][kind] = result
    if not row["references"]:
        row["status"] = "reference_missing" if frame.missing else "no_reference"
        if frame.missing:
            row["reason"] = frame.missing
    else:
        row["status"] = "compared"
    row["verdict"] = verdict(row)
    return row


def verdict(row):
    refs = row["references"]
    if row["status"] == "incomparable":
        return "不可比"
    if row["status"] == "reference_missing":
        return f"缺参考（{row['reason']}）"
    if not refs:
        return "无参考（此帧没有选中的绘制，也没有阶段参考）"
    if any(r["badPixels"] for r in refs.values()):
        where = "、".join(KIND_ZH[k] for k, r in refs.items() if r["badPixels"])
        return f"检测到差异（{where}）"
    if any(r.get("exported", {}).get("badPixels") for r in refs.values()):
        return "检测到差异（导出文件）"
    if "stage" in refs:
        return "特效阶段一致"
    return "选中区间一致；首尾未核对（缺少阶段参考）"


def cause_hints(frames, rows, tol=Tolerance(), empty=None):
    """Causes are named only with independent evidence; everything else stays 原因待定.

    `empty`: change mask of a confirmed empty-scene control take (see `empty_mask`)."""
    by_index = {f.index: f for f in frames}
    order = [f.index for f in frames]
    hints = {}
    for row in rows:
        refs = row["references"]
        if row["status"] != "compared":
            continue
        frame = by_index[row["index"]]
        found = []
        for kind, result in refs.items():
            if result["badPixels"] == 0:
                exported = result.get("exported")
                if exported and exported["badPixels"]:
                    found.append({"reference": kind, "cause": "导出损失",
                                  "evidence": "用录制图层重组一致，用导出文件解出的图层重组不一致"})
                continue
            before, after = getattr(frame, kind)
            if empty is not None:
                masks, _, _, _ = classify(before, after, frame.gain, frame.emission, tol)
                bad = masks["missing"] | masks["extra"] | masks["mismatch"]
                explained = int((bad & empty).sum())
                if explained == int(bad.sum()):
                    found.append({"reference": kind, "cause": "空场也变化",
                                  "evidence": f"{explained} 个差异像素在已确认的空场对照中同样变化"})
                    continue
                if explained:
                    found.append({"reference": kind, "cause": "原因待定",
                                  "evidence": f"其中 {explained} 个差异像素空场也变化，"
                                              f"其余 {int(bad.sum()) - explained} 个在空场对照中不变"})
                    continue
            position = order.index(frame.index)
            best = None
            for offset in (-1, 1):
                p = position + offset
                if 0 <= p < len(order):
                    other = by_index[order[p]]
                    masks, _, _, _ = classify(before, after, other.gain, other.emission, tol)
                    count = int(sum(m.sum() for m in masks.values()))
                    if count * 2 < result["badPixels"] and (best is None or count < best[1]):
                        best = (offset, count)
            if best:
                found.append({"reference": kind, "cause": "疑似错帧", "offset": best[0],
                              "evidence": f"改用第 {order[position + best[0]]} 帧的图层重组，差异像素从 "
                                          f"{result['badPixels']} 降到 {best[1]}"})
            elif frame.affine_mismatch and result["classes"]["mismatch"]["pixels"]:
                found.append({"reference": kind, "cause": "疑似混合模型误差",
                              "evidence": "录制时灰底板检查也报告不一致，且差异落在图层改动的位置"})
            else:
                found.append({"reference": kind, "cause": "原因待定",
                              "evidence": "只能确定差异的位置和大小；漏选、混合模型或其他原因需要另外的证据"})
        if found:
            hints[row["index"]] = found
    return hints


def compare_sequence(frames, tol=Tolerance(), focus=(), empty=None):
    rows = [compare_frame(f, tol) for f in frames]
    for frame, row in zip(frames, rows):
        if frame.stage_note and "stage" not in row["references"]:
            row["stageNote"] = frame.stage_note
    hints = cause_hints(frames, rows, tol, None if empty is None else empty["mask"])
    for row in rows:
        row["causes"] = hints.get(row["index"], [])
    compared = [r for r in rows if r["status"] == "compared"]
    with_stage = [r for r in compared if "stage" in r["references"]]
    flagged = [r for r in rows if r.get("verdict", "").startswith("检测到差异")]
    offsets = [c["offset"] for r in rows for c in r["causes"] if c["cause"] == "疑似错帧"]
    summary = {
        "schema": "reference-compare/1",
        "frames": len(rows),
        "compared": len(compared),
        "noReference": [r["index"] for r in rows if r["status"] == "no_reference"],
        "referenceMissing": [{"index": r["index"], "present": r["present"], "reason": r["reason"]}
                             for r in rows if r["status"] == "reference_missing"],
        "incomparable": [{"index": r["index"], "present": r["present"], "reason": r["reason"]}
                         for r in rows if r["status"] == "incomparable"],
        "withStageReference": len(with_stage),
        "framesWithDifferences": [r["index"] for r in flagged],
        "worst": [r["index"] for r in sorted(flagged, key=severity, reverse=True)[:5]],
        "blindSpots": blind_spots(rows),
        "emptyControl": None if empty is None else {k: v for k, v in empty.items() if k != "mask"},
        "sequenceOffset": (max(set(offsets), key=offsets.count)
                           if offsets and offsets.count(max(set(offsets), key=offsets.count)) * 2 > len(compared) else None),
    }
    if focus:
        wanted = set()
        for f in focus:
            wanted.update(range(f - 2, f + 3))
        summary["focus"] = [{"index": r["index"], "verdict": r.get("verdict"), "status": r["status"]}
                            for r in rows if r["index"] in wanted]
    return summary, rows


def severity(row):
    return max((r["badPixels"] * r["maxError"] for r in row["references"].values()), default=0.0)


def blind_spots(rows):
    gaps = []
    interval_only = [r["index"] for r in rows if r["status"] == "compared" and "stage" not in r["references"]]
    if interval_only:
        notes = sorted({r["stageNote"] for r in rows if r["index"] in interval_only and r.get("stageNote")})
        gaps.append({"what": "首尾盲区", "frames": interval_only,
                     "detail": "这些帧只有选中区间参考：首笔选中绘制之前、末笔选中绘制之后的绘制没有观察到"
                               + ("（阶段窗口：" + "、".join(notes) + "）" if notes else "")})
    none = [r["index"] for r in rows if r["status"] == "no_reference"]
    if none:
        gaps.append({"what": "无参考帧", "frames": none,
                     "detail": "这些帧没有选中的绘制，也没有阶段参考；此时出现的特效无法核对"})
    dropped = [r["index"] for r in rows if r["status"] == "reference_missing"]
    if dropped:
        reasons = sorted({r["reason"] for r in rows if r["status"] == "reference_missing"})
        gaps.append({"what": "缺参考帧", "frames": dropped,
                     "detail": "录制时为保主素材主动跳过了这些帧的参考（" + "、".join(reasons) + "）"})
    return gaps


# --- output ---------------------------------------------------------------

def to_display(linear):
    """Linear scene RGB shown through the sRGB curve, clipped to [0, 1]. For viewing only."""
    x = np.clip(linear, 0.0, 1.0)
    srgb = np.where(x <= 0.0031308, 12.92 * x, 1.055 * np.power(x, 1 / 2.4) - 0.055)
    return (srgb * 255 + 0.5).astype(np.uint8)


def heat(error, scale):
    t = np.clip(error / scale, 0, 1)
    rgb = np.stack([np.clip(3 * t, 0, 1), np.clip(3 * t - 1, 0, 1), np.clip(3 * t - 2, 0, 1)], axis=-1)
    return (rgb * 255 + 0.5).astype(np.uint8)


def triptych(frame, kind, path, tol=Tolerance()):
    from PIL import Image
    before, after = getattr(frame, kind)
    masks, error, _, recomposed = classify(before, after, frame.gain, frame.emission, tol)
    bad = masks["missing"] | masks["extra"] | masks["mismatch"]
    scale = max(float(error[bad].max()) if bad.any() else tol.absolute * 8, tol.absolute * 8)
    box = None
    if max(after.shape[:2]) > 512 and bad.any():
        # Large frames: show the region around the differences (64 px margin).
        x0, y0, x1, y1 = bbox(bad)
        h, w = after.shape[:2]
        box = [max(0, x0 - 64), max(0, y0 - 64), min(w, x1 + 64), min(h, y1 + 64)]
        sl = (slice(box[1], box[3]), slice(box[0], box[2]))
        after, recomposed, error = after[sl], recomposed[sl], error[sl]
    strip = np.concatenate([to_display(after), to_display(recomposed), heat(error, scale)], axis=1)
    Image.fromarray(strip).save(path)
    return scale


def write_report(frames, summary, rows, out, tol=Tolerance()):
    out = Path(out)
    out.mkdir(parents=True, exist_ok=True)
    (out / "frames.json").write_text(json.dumps(rows, ensure_ascii=False, indent=1), encoding="utf-8")
    (out / "summary.json").write_text(json.dumps(summary, ensure_ascii=False, indent=1), encoding="utf-8")
    by_index = {f.index: f for f in frames}
    lines = ["# 同帧参考比较", "",
             f"共 {summary['frames']} 帧；可比较 {summary['compared']} 帧（其中有特效阶段参考 {summary['withStageReference']} 帧）。",
             f"无参考 {len(summary['noReference'])} 帧；不可比 {len(summary['incomparable'])} 帧；"
             f"检测到差异 {len(summary['framesWithDifferences'])} 帧。", "",
             "图片：左为游戏 RT0（after），中为 before × Multiply + Add 重组，右为差异热度图。"
             "前两张为线性数据按 sRGB 曲线显示，不是最终显示画面。", ""]
    if summary.get("emptyControl"):
        e = summary["emptyControl"]
        lines += [f"空场对照：{e['frames']} 帧，空场中变化的像素 {e['pixels']}（这些位置的差异标为“空场也变化”）。", ""]
    else:
        lines += ["没有已确认的空场对照：差异原因除有其他证据外一律为“原因待定”。", ""]
    if summary["sequenceOffset"] is not None:
        lines += [f"**整段疑似错帧：**多数有差异的帧改用相邻 {summary['sequenceOffset']:+d} 帧的图层后差异明显减小。", ""]
    lines += ["## 最差的帧", ""]
    for index in summary["worst"]:
        row = next(r for r in rows if r["index"] == index)
        for kind, result in row["references"].items():
            if not result["badPixels"]:
                continue
            name = f"frame-{index:06}-{kind}.png"
            scale = triptych(by_index[index], kind, out / name, tol)
            parts = [f"{CLASS_ZH[c]} {result['classes'][c]['pixels']} 像素（范围 {result['classes'][c]['bbox']}）"
                     for c in CLASSES if result["classes"][c]["pixels"]]
            lines += [f"### 第 {index} 帧（Present {row['present']}） · {KIND_ZH[kind]}", "",
                      f"差异像素 {result['badPixels']}，最大误差 {result['maxError']:.4f}（线性）；" + "；".join(parts) + "。",
                      "原因：" + "；".join(f"{c['cause']}（{c['evidence']}）" for c in row["causes"] if c["reference"] == kind),
                      f"热度图满量程 {scale:.4f}。", "", f"![]({name})", ""]
    lines += ["## 看不到的部分", ""]
    for gap in summary["blindSpots"]:
        frames_text = _ranges(gap["frames"])
        lines += [f"- **{gap['what']}**：第 {frames_text} 帧。{gap['detail']}。"]
    if not summary["blindSpots"]:
        lines += ["- 无。"]
    for item in summary["incomparable"]:
        lines += [f"- **不可比**：第 {item['index']} 帧（Present {item['present']}），{item['reason']}。"]
    (out / "report.md").write_text("\n".join(lines) + "\n", encoding="utf-8")


def _ranges(values):
    values = sorted(values)
    parts, start = [], None
    for i, v in enumerate(values):
        if start is None:
            start = v
        if i + 1 == len(values) or values[i + 1] != v + 1:
            parts.append(str(start) if start == v else f"{start}–{v}")
            start = None
    return "、".join(parts)


# --- input ----------------------------------------------------------------

class IndexFrame:
    """One frame of a recording index, decoded lazily (full-target arrays are large)."""

    def __init__(self, folder, row, width, height):
        self.folder, self.row, self.width, self.height = folder, row, width, height
        self.index, self.present = row["index"], row.get("present")
        status = row.get("referenceStatus", "")
        self.comparable = status != "incomparable"
        self.reason = row.get("referenceReason", "")
        self.missing = (row.get("referenceReason") or status) if status in ("skipped", "write_failed") else ""
        self.affine_mismatch = bool(row.get("affineMismatch", False))
        self.exported = None
        self.exported = None
        self._captured = status == "captured" and "referenceFile" in row
        stage = row.get("stageStatus")
        self._stage = stage == "captured" and "stageFile" in row
        self.stage_note = "" if stage in (None, "captured") else (
            stage + ("：" + row["stageReason"] if row.get("stageReason") else ""))

    @property
    def gain(self):
        return _lazy(("layers", self.folder, self.index), self._layers)[0]

    @property
    def emission(self):
        return _lazy(("layers", self.folder, self.index), self._layers)[1]

    @property
    def interval(self):
        if not self._captured:
            return None
        return _lazy(("reference", self.folder, self.index), self._reference)

    @property
    def stage(self):
        if not self._stage:
            return None
        return _lazy(("stage", self.folder, self.index), self._stage_window)

    def _stage_window(self):
        import raw_pack
        data = raw_pack.frame_bytes(self.folder / self.row["stageFile"])
        return decode_fanref(data, self.width, self.height, self.row, STAGE_MAGIC)

    def _layers(self):
        import pack_fan_operations
        emission, gain, _, _ = pack_fan_operations.decode_frame(self.folder / self.row["file"], self.row,
                                                                self.width, self.height)
        return gain.astype(np.float32), emission.astype(np.float32)

    def _reference(self):
        import raw_pack
        data = raw_pack.frame_bytes(self.folder / self.row["referenceFile"])
        return decode_fanref(data, self.width, self.height, self.row)


_CACHE = {}
_ORDER = []


def _lazy(key, load, keep=8):
    if key not in _CACHE:
        _CACHE[key] = load()
        _ORDER.append(key)
        while len(_ORDER) > keep:
            _CACHE.pop(_ORDER.pop(0), None)
    return _CACHE[key]


REF_MAGIC, STAGE_MAGIC, REF_EDGE = b"FANREF01", b"FANSTG01", 16
REF_TILE = 4 + REF_EDGE * REF_EDGE * 12


def decode_fanref(data, width, height, row=None, magic=REF_MAGIC):
    """FANREF01 / FANSTG01 tiles -> (before, after); untouched tiles are 0 in both (no change there)."""
    import struct
    if data[:8] != magic:
        raise ValueError(f"not a {magic.decode()} payload")
    w, h, edge, tiles, index, present = struct.unpack_from("<6I", data, 8)
    if (w, h, edge) != (width, height, REF_EDGE) or len(data) != 32 + tiles * REF_TILE:
        raise ValueError("the .fanref geometry disagrees with the recording")
    if row is not None and (index != row["index"] or present != row.get("present")):
        raise ValueError(f"the .fanref of frame {row['index']} belongs to frame {index} (Present {present})")
    tiles_x, tiles_y = -(-w // edge), -(-h // edge)
    before = np.zeros((tiles_y * edge, tiles_x * edge, 3), np.float32)
    after = np.zeros_like(before)
    if tiles:
        records = np.frombuffer(data, np.dtype([("id", "<u4"), ("rgb", "<f2", (edge, edge, 6))]), tiles, 32)
        ids = records["id"]
        if np.any(ids >= tiles_x * tiles_y) or len(np.unique(ids)) != len(ids):
            raise ValueError("invalid tile ids in the .fanref")
        rgb = records["rgb"].astype(np.float32)
        b = before.reshape(tiles_y, edge, tiles_x, edge, 3).swapaxes(1, 2)
        a = after.reshape(tiles_y, edge, tiles_x, edge, 3).swapaxes(1, 2)
        b[ids // tiles_x, ids % tiles_x] = rgb[..., :3]
        a[ids // tiles_x, ids % tiles_x] = rgb[..., 3:]
    return before[:h, :w], after[:h, :w]


def load_index(path, with_record=False):
    path = Path(path)
    record = json.loads(path.read_bytes())
    if record.get("referenceMode") != "selected_interval":
        raise ValueError("this recording was made without the same-frame reference")
    w, h = record["fullTargetWidth"], record["fullTargetHeight"]
    frames = [IndexFrame(path.parent, row, w, h) for row in record["frames"]]
    return (frames, record) if with_record else frames


def empty_mask(frames, record, size, tol=Tolerance()):
    """Change mask of an empty-scene control take, or None with the reason it is not usable.

    Confirmed = same target size, the stage window was recorded, and no selected
    draw happened in any frame (every interval status is no_selection)."""
    if (record["fullTargetWidth"], record["fullTargetHeight"]) != size:
        return None, "空场对照的画面尺寸不同"
    if not record.get("stageMode"):
        return None, "空场对照没有阶段窗口"
    selected = [f.index for f in frames if f.row.get("referenceStatus") != "no_selection"]
    if selected:
        return None, f"空场对照中有 {len(selected)} 帧出现了选中的绘制，不能确认为空场"
    mask, used = np.zeros(size[::-1], bool), 0
    for f in frames:
        if f.stage is None:
            continue
        before, after = f.stage
        mask |= np.abs(after - before).max(axis=-1) > _limit(after, before, tol)
        used += 1
    if not used:
        return None, "空场对照没有可用的阶段窗口帧"
    return {"mask": dilate(mask, 1), "frames": used, "pixels": int(mask.sum())}, ""


def load_npz(path):
    with np.load(path) as data:
        get = lambda k: data[k].astype(np.float32) if k in data else None
        pair = lambda a, b: (get(a), get(b)) if a in data and b in data else None
        exported = pair("exported_gain", "exported_emission")
        return FrameInput(
            index=int(data["index"]), gain=get("gain"), emission=get("emission"),
            interval=pair("interval_before", "interval_after"), stage=pair("stage_before", "stage_after"),
            comparable=bool(data["comparable"]) if "comparable" in data else True,
            reason=str(data["reason"]) if "reason" in data else "",
            affine_mismatch=bool(data["affine_mismatch"]) if "affine_mismatch" in data else False,
            exported=exported)


def save_npz(path, frame: FrameInput):
    data = {"index": frame.index, "gain": frame.gain, "emission": frame.emission,
            "comparable": frame.comparable, "reason": frame.reason, "affine_mismatch": frame.affine_mismatch}
    for kind in ("interval", "stage"):
        pair = getattr(frame, kind)
        if pair is not None:
            data[f"{kind}_before"], data[f"{kind}_after"] = pair
    if frame.exported is not None:
        data["exported_gain"], data["exported_emission"] = frame.exported
    np.savez_compressed(path, **data)


def main(argv=None):
    cli = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    source = cli.add_mutually_exclusive_group(required=True)
    source.add_argument("--index", type=Path, help="recording index of a take made with the reference")
    source.add_argument("--npz-dir", type=Path)
    cli.add_argument("--out", type=Path, required=True)
    cli.add_argument("--focus", default="", help="comma-separated frame indices to report with ±2 neighbours")
    cli.add_argument("--empty", type=Path, help="index of a confirmed empty-scene take at the same camera position")
    args = cli.parse_args(argv)
    if args.index:
        frames, record = load_index(args.index, with_record=True)
    else:
        frames = [load_npz(p) for p in sorted(args.npz_dir.glob("frame-*.npz"))]
    if not frames:
        cli.error("no frames")
    empty = None
    if args.empty:
        if not args.index:
            cli.error("--empty needs --index")
        control, control_record = load_index(args.empty, with_record=True)
        empty, why = empty_mask(control, control_record, (record["fullTargetWidth"], record["fullTargetHeight"]))
        if empty is None:
            print(f"空场对照未采用：{why}；差异原因保持待定", file=sys.stderr)
    focus = [int(x) for x in args.focus.split(",") if x.strip()]
    summary, rows = compare_sequence(frames, focus=focus, empty=empty)
    write_report(frames, summary, rows, args.out)
    print(json.dumps({k: summary[k] for k in ("frames", "compared", "framesWithDifferences", "noReference",
                                              "referenceMissing")}, ensure_ascii=False))
    return 0


if __name__ == "__main__":
    sys.exit(main())
