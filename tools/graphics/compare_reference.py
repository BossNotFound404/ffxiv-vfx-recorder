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
            it also holds scene draws that blend into the same target. Its
            verdicts say so: 规则 C 观察窗口内未检出差异 / 规则 C 窗口内有未解释差异.

Every frame states, per reference, either the comparison or why it is absent
(主动抽样跳过, 预算不足, 无选中绘制, 多目标不可比, 写入失败, ...). A frame
without any comparison is never counted as a frame without differences.

Optional designated empty sample (`--empty`): a take the operator designates
as the same camera position with the target effect stopped. The tool checks
only what it can verify (size, reference type, usable frames, no selected
draw); it cannot verify the camera or that nothing else flashed. Differences
that fall where the sample also changed are marked 与指定空场样本的变化区域重叠,
with the raw, overlapping and non-overlapping pixel counts; the raw
differences stay in every count and picture.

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
    stage_note: str = ""                 # legacy free-text note why there is no stage window
    # Per reference: why it is absent this frame (recorder status and reason), and
    # where the stage window comes from ("verified" boundary or the recorder's "rule_c").
    interval_status: str = ""
    interval_reason: str = ""
    stage_status: str = ""
    stage_reason: str = ""
    stage_source: str = "verified"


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


import struct as _struct
import zlib as _zlib
# Every way reading a file can fail: missing, truncated, corrupt compression, wrong identity.
READ_ERRORS = (OSError, ValueError, KeyError, TypeError, _struct.error, _zlib.error)

ABSENT_ZH = {"sampled_out": "主动抽样跳过", "budget": "预算不足", "no_selection": "无选中绘制",
             "no_stage_draw": "窗口内无规则 C 绘制", "incomparable": "不可比", "multiple_targets": "多目标不可比",
             "write_failed": "写入失败", "read_failed": "回读失败", "readback_busy": "回读未及时完成（让路主帧）",
             "not_contained": "阶段窗口未完整包含选中绘制", "setup_failed": "参考初始化失败",
             "unreadable": "参考文件无法读取", "nonfinite": "参考含非有限值",
             "skipped": "跳过", "not_requested": "未请求"}
MISSING_KINDS = ("sampled_out", "budget", "write_failed", "read_failed", "readback_busy", "setup_failed",
                 "unreadable", "nonfinite", "skipped")


def absent_category(status, reason):
    """Recorder status + reason -> one reporting category (see ABSENT_ZH)."""
    reason = reason or ""
    if status in ("", None):
        return "not_requested"
    if status == "incomparable":
        if "multiple_targets" in reason:
            return "multiple_targets"
        return "not_contained" if "does_not_contain_selection" in reason else "incomparable"
    if status == "skipped":
        if "sampled_out" in reason:
            return "sampled_out"
        if "readback_busy" in reason:
            return "readback_busy"
        if any(k in reason for k in ("limit", "reserve", "ring_full", "yields_to_interval", "reclaimed")):
            return "budget"
        if any(k in reason for k in ("read_failed", "copy_failed", "unrepresentable")):
            return "read_failed"
        if any(k in reason for k in ("texture_failed", "shader_failed", "create_failed", "command_list_failed",
                                     "deferred_context_failed", "counter_failed", "output_failed", "plates_unavailable")):
            return "setup_failed"
        return "skipped"
    return status if status in ABSENT_ZH else "skipped"


def _absence(frame, kind):
    """Why a reference is absent this frame: (category, reason)."""
    if kind == "interval":
        if frame.interval_status:
            return absent_category(frame.interval_status, frame.interval_reason), frame.interval_reason
        if frame.missing:
            return absent_category("skipped", frame.missing), frame.missing
        return "no_selection", ""
    if frame.stage_status:
        return absent_category(frame.stage_status, frame.stage_reason), frame.stage_reason
    return ("skipped", frame.stage_note) if frame.stage_note else ("not_requested", "")


def ref_label(row, kind):
    if kind == "interval":
        return "选中区间"
    source = row.get("stageSource")
    return {"rule_c": "规则 C 观察窗口", "unknown": "未知类型的阶段窗口"}.get(source, "特效阶段")


def compare_frame(frame: FrameInput, tol=Tolerance()):
    row = {"index": frame.index, "present": frame.present, "references": {}, "absent": {},
           "affineMismatch": frame.affine_mismatch, "stageSource": frame.stage_source}
    if not frame.comparable:
        row.update(status="incomparable", reason=frame.reason or "参考画面不是来自同一有效目标", verdict="不可比")
        return row
    try:
        gain, emission = frame.gain, frame.emission   # read once; a failure is the frame's, not a window's
    except READ_ERRORS as error:
        row.update(status="incomparable", reason=f"主数据无法读取：{error}", verdict="不可比")
        return row
    for kind in ("interval", "stage"):
        try:
            pair = getattr(frame, kind)
        except READ_ERRORS as error:
            # A missing or damaged file only removes this window (S6c, I06).
            row["absent"][kind] = {"category": "unreadable", "label": ABSENT_ZH["unreadable"], "reason": str(error)}
            continue
        if pair is None:
            category, reason = _absence(frame, kind)
            if category != "not_requested":
                row["absent"][kind] = {"category": category, "label": ABSENT_ZH[category], "reason": reason}
            continue
        before, after = pair
        if getattr(frame, kind + "_nonfinite", False) or not (np.isfinite(before).all() and np.isfinite(after).all()):
            # Non-finite values would slip through the thresholds: never "without differences".
            row["absent"][kind] = {"category": "nonfinite", "label": ABSENT_ZH["nonfinite"],
                                   "reason": f"{kind}_nonfinite"}
            continue
        masks, error, active, _ = classify(before, after, gain, emission, tol)
        result = _summary(masks, error, active)
        if frame.exported is not None and result["badPixels"] == 0:
            emasks, eerror, eactive, _ = classify(before, after, *frame.exported, tol)
            exported = _summary(emasks, eerror, eactive)
            result["exported"] = exported
        row["references"][kind] = result
    if row["references"]:
        row["status"] = "compared"
    else:
        categories = [a["category"] for a in row["absent"].values()]
        if any(c in ("incomparable", "multiple_targets", "not_contained") for c in categories):
            row["status"] = "incomparable"
            row["reason"] = next(a["reason"] or a["label"] for a in row["absent"].values()
                                 if a["category"] in ("incomparable", "multiple_targets", "not_contained"))
        elif any(c in MISSING_KINDS for c in categories):
            row["status"] = "reference_missing"
            row["reason"] = next(a["reason"] or a["label"] for a in row["absent"].values()
                                 if a["category"] in MISSING_KINDS)
        else:
            row["status"] = "no_reference"
    row["verdict"] = verdict(row)
    return row


def has_difference(row):
    return any(r["badPixels"] or r.get("exported", {}).get("badPixels") for r in row["references"].values())


def verdict(row):
    """One sentence per frame; JSON, Markdown and pictures use the same wording."""
    refs = row["references"]
    if row["status"] == "incomparable":
        return "不可比"
    if row["status"] == "reference_missing":
        return f"缺参考（{row['reason']}）"
    if not refs:
        return "无参考（此帧没有选中的绘制，也没有阶段参考）"
    parts = []
    for kind, result in refs.items():
        label = ref_label(row, kind)
        if result["badPixels"]:
            named = [c["cause"] for c in row.get("causes", []) if c["reference"] == kind and c["cause"] != "原因待定"]
            overlap = result.get("emptyOverlap")
            note = (f"（其中 {overlap['overlap']} 像素与指定空场样本的变化区域重叠）"
                    if overlap and overlap["overlap"] else "")
            parts.append(f"{label}检测到差异（{'、'.join(named)}）{note}" if named else f"{label}内有未解释差异{note}")
        elif result.get("exported", {}).get("badPixels"):
            parts.append(f"{label}：导出文件检测到差异")
        else:
            parts.append(f"{label}内未检出差异")
    for kind, absent in row["absent"].items():
        parts.append(f"{ref_label(row, kind)}：{absent['label']}")
    if "stage" not in refs:
        parts.append("首尾未核对")
    text = "；".join(parts)
    return ("检测到差异：" + text) if has_difference(row) else text


def cause_hints(frames, rows, tol=Tolerance(), empty=None):
    """Causes are named only with independent evidence; everything else stays 原因待定.

    `empty`: change mask of an operator-designated empty sample (see `empty_mask`). It only
    marks where differences overlap the sample's changes; it never removes a difference."""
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
            try:
                # Read again (the cache may have evicted it); a file that fails now only
                # leaves the cause open (S6e, I04).
                before, after = getattr(frame, kind)
                gain, emission = frame.gain, frame.emission
            except READ_ERRORS as error:
                found.append({"reference": kind, "cause": "原因待定",
                              "evidence": f"复核时数据无法再次读取（{error}），未做进一步判断"})
                continue
            overlap = None
            if empty is not None:
                masks, _, _, _ = classify(before, after, gain, emission, tol)
                bad = masks["missing"] | masks["extra"] | masks["mismatch"]
                raw, shared = int(bad.sum()), int((bad & empty["mask"]).sum())
                overlap = {"raw": raw, "overlap": shared, "outside": raw - shared,
                           "overlapWithin1px": int((bad & empty["tolerant"]).sum())}
                result["emptyOverlap"] = overlap
            position = order.index(frame.index)
            best = None
            for offset in (-1, 1):
                p = position + offset
                if 0 <= p < len(order):
                    other = by_index[order[p]]
                    try:
                        masks, _, _, _ = classify(before, after, other.gain, other.emission, tol)
                    except READ_ERRORS:
                        continue   # an unreadable neighbour is no evidence either way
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
                evidence = "只能确定差异的位置和大小；漏选、混合模型或其他原因需要另外的证据"
                if overlap and overlap["overlap"]:
                    # Overlap is a location, not an attribution: the cause stays open (S6c, M02).
                    evidence = (f"原始差异 {overlap['raw']} 像素，其中 {overlap['overlap']} 与指定空场样本的变化区域重叠，"
                                f"{overlap['outside']} 不重叠（放宽 1 像素时重叠 {overlap['overlapWithin1px']}）；"
                                + evidence)
                found.append({"reference": kind, "cause": "原因待定", "evidence": evidence})
        if found:
            hints[row["index"]] = found
    return hints


def compare_sequence(frames, tol=Tolerance(), focus=(), empty=None):
    _CACHE.clear()   # nothing decoded for an earlier comparison is reused (S6f)
    _ORDER.clear()
    rows = [compare_frame(f, tol) for f in frames]
    if empty is not None and "tolerant" not in empty:
        empty = dict(empty, tolerant=dilate(empty["mask"], 1))
    hints = cause_hints(frames, rows, tol, empty)
    for row in rows:
        row["causes"] = hints.get(row["index"], [])
        if row["status"] == "compared":
            row["verdict"] = verdict(row)
    compared = [r for r in rows if r["status"] == "compared"]
    with_stage = [r for r in compared if "stage" in r["references"]]
    flagged = [r for r in compared if has_difference(r)]
    absent = {}
    for r in rows:
        for kind, a in r.get("absent", {}).items():
            absent.setdefault(kind, {}).setdefault(a["label"], []).append(r["index"])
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
        # Only frames that were actually compared can be without differences.
        "framesWithoutDifferences": len(compared) - len(flagged),
        "unobserved": [r["index"] for r in rows if r["status"] != "compared"],
        "absentByReference": {kind: {label: idx for label, idx in by.items()} for kind, by in absent.items()},
        "framesWithDifferences": [r["index"] for r in flagged],
        "worst": [r["index"] for r in sorted(flagged, key=severity, reverse=True)[:5]],
        "blindSpots": blind_spots(rows),
        "emptySample": None if empty is None else {k: v for k, v in empty.items() if k not in ("mask", "tolerant")},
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
        notes = sorted({r["absent"]["stage"]["label"] for r in rows
                        if r["index"] in interval_only and "stage" in r.get("absent", {})})
        gaps.append({"what": "首尾盲区", "frames": interval_only,
                     "detail": "这些帧只有选中区间参考：首笔选中绘制之前、末笔选中绘制之后的绘制没有观察到"
                               + ("（阶段窗口：" + "、".join(notes) + "）" if notes else "")})
    none = [r["index"] for r in rows if r["status"] == "no_reference"]
    if none:
        gaps.append({"what": "无参考帧", "frames": none,
                     "detail": "这些帧没有选中的绘制，也没有阶段参考；此时出现的特效无法核对"})
    dropped = [r["index"] for r in rows if r["status"] == "reference_missing"]
    if dropped:
        labels = sorted({f"{a['label']}（{a['reason']}）" if a["reason"] else a["label"]
                         for r in rows if r["status"] == "reference_missing" for a in r["absent"].values()})
        gaps.append({"what": "缺参考帧", "frames": dropped,
                     "detail": "这些帧录制时没有留下参考：" + "、".join(labels) + "；两次观察之间出现的变化无法核对"})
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


def write_report(frames, summary, rows, out, tol=Tolerance(), empty=None):
    out = Path(out)
    out.mkdir(parents=True, exist_ok=True)
    (out / "frames.json").write_text(json.dumps(rows, ensure_ascii=False, indent=1), encoding="utf-8")
    (out / "summary.json").write_text(json.dumps(summary, ensure_ascii=False, indent=1), encoding="utf-8")
    by_index = {f.index: f for f in frames}
    lines = ["# 同帧参考比较", "",
             f"共 {summary['frames']} 帧；实际比较 {summary['compared']} 帧（其中有阶段窗口 {summary['withStageReference']} 帧）："
             f"检测到差异 {len(summary['framesWithDifferences'])} 帧，未检出差异 {summary['framesWithoutDifferences']} 帧。",
             f"未观测 {len(summary['unobserved'])} 帧（无参考 {len(summary['noReference'])}、缺参考 "
             f"{len(summary['referenceMissing'])}、不可比 {len(summary['incomparable'])}），不计入未检出差异。", "",
             *(["规则 C 观察窗口是实验性观察范围：窗口内未检出差异不代表特效已完整录下。", ""]
               if any(r.get("stageSource") == "rule_c" for r in rows) else []),
             "图片：左为游戏 RT0（after），中为 before × Multiply + Add 重组，右为差异热度图。"
             "前两张为线性数据按 sRGB 曲线显示，不是最终显示画面。", ""]
    if summary.get("emptySample"):
        e = summary["emptySample"]
        lines += [f"指定空场样本（由操作者指定同机位、目标特效已停止；工具只核实了 {e['checked']}）："
                  f"{e['frames']} 帧，样本中变化的像素 {e['pixels']}。与它重叠的差异只作标注，原始差异全部照常计入。", ""]
        if empty is not None:
            from PIL import Image
            Image.fromarray((empty["mask"] * 255).astype(np.uint8)).save(out / "empty-sample-mask.png")   # raw, not widened
            lines += ["![指定空场样本的变化区域](empty-sample-mask.png)", ""]
    else:
        lines += ["没有指定空场样本：差异原因除有其他证据外一律为“原因待定”。", ""]
    if summary["sequenceOffset"] is not None:
        lines += [f"**整段疑似错帧：**多数有差异的帧改用相邻 {summary['sequenceOffset']:+d} 帧的图层后差异明显减小。", ""]
    lines += ["## 最差的帧", ""]
    for index in summary["worst"]:
        row = next(r for r in rows if r["index"] == index)
        for kind, result in row["references"].items():
            if not result["badPixels"]:
                continue
            name = f"frame-{index:06}-{kind}.png"
            try:
                scale = triptych(by_index[index], kind, out / name, tol)
            except READ_ERRORS as error:
                scale = None   # the verdict stands; only the picture is missing (S6e, I04)
                picture_error = str(error)
            parts = [f"{CLASS_ZH[c]} {result['classes'][c]['pixels']} 像素（范围 {result['classes'][c]['bbox']}）"
                     for c in CLASSES if result["classes"][c]["pixels"]]
            overlap = result.get("emptyOverlap")
            lines += [f"### 第 {index} 帧（Present {row['present']}） · {ref_label(row, kind)}", "",
                      f"结论：{row['verdict']}。",
                      f"差异像素 {result['badPixels']}，最大误差 {result['maxError']:.4f}（线性）；" + "；".join(parts) + "。",
                      *([f"与指定空场样本的变化区域：原始 {overlap['raw']}、重叠 {overlap['overlap']}、"
                         f"不重叠 {overlap['outside']} 像素。"] if overlap else []),
                      "原因：" + "；".join(f"{c['cause']}（{c['evidence']}）" for c in row["causes"] if c["reference"] == kind),
                      *([f"热度图满量程 {scale:.4f}。", "", f"![]({name})"] if scale is not None else
                        [f"图片无法生成：数据无法再次读取（{picture_error}）。"]), ""]
    lines += ["## 看不到的部分", ""]
    for kind, by in summary.get("absentByReference", {}).items():
        name = "选中区间" if kind == "interval" else "阶段窗口"
        for label, idx in by.items():
            lines += [f"- {name}{label}：第 {_ranges(idx)} 帧。"]
    for gap in summary["blindSpots"]:
        frames_text = _ranges(gap["frames"])
        lines += [f"- **{gap['what']}**：第 {frames_text} 帧。{gap['detail']}。"]
    if not summary["blindSpots"] and not summary.get("absentByReference"):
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

    def __init__(self, folder, row, width, height, stage_source="rule_c"):
        self.folder, self.row, self.width, self.height = folder, row, width, height
        self.index, self.present = row["index"], row.get("present")
        # A take with a reference names a status for every frame. The recorder leaves the
        # fields out only when it could not write them (S6f): never read that as "no selected draw".
        status = row.get("referenceStatus", "write_failed")
        # Each reference carries its own status: an incomparable or skipped interval
        # does not hide a valid stage window of the same frame.
        self.comparable, self.reason, self.missing, self.stage_note = True, "", "", ""
        self.interval_status, self.interval_reason = status, row.get("referenceReason",
                                                                          "" if "referenceStatus" in row else
                                                                          "reference_fields_missing")
        self.stage_status, self.stage_reason = row.get("stageStatus", ""), row.get("stageReason", "")
        if not self.stage_status and stage_source != "none" and "referenceStatus" not in row:
            # The take asked for stage windows but this frame has no reference fields
            # at all: they could not be written, not "not requested" (S8, astra M02).
            self.stage_status, self.stage_reason = "write_failed", "stage_fields_missing"
        self.stage_source = stage_source
        self.interval_nonfinite = bool(row.get("referenceNonFinite", False))
        self.stage_nonfinite = bool(row.get("stageNonFinite", False))
        self.affine_mismatch = bool(row.get("affineMismatch", False))
        self.exported = None
        self._captured = status == "captured"
        self._stage = self.stage_status == "captured"

    def _file(self, field, what):
        """The index's file name for `field`; a missing or non-string name is a read error."""
        name = self.row.get(field)
        if not isinstance(name, str) or not name:
            raise KeyError(f"索引声明{what}已采集，但文件名缺失或无效") if name is None else \
                TypeError(f"索引中{what}的文件名不是有效字符串：{name!r}")
        return self.folder / name

    def _key(self, kind, path, field=None):
        # Keyed by file, its version on disk, size and the identity the file must carry
        # (S6c I05, S6d, S6e, S6f): a cached payload is never handed to another frame or
        # target size, nor used after the file was replaced or packed.
        import raw_pack
        # The declared size and tile count are part of the key: a payload checked
        # against one declaration is not handed to another (S8, astra M03).
        declared = (self.row.get(field + "Bytes"), self.row.get(field + "Tiles")) if field else ()
        return (kind, str(path), raw_pack.frame_version(path), self.width, self.height, self.index, self.present, *declared)

    def _payload(self, field):
        """The file named by `field`, checked against the size and tile count the index declares."""
        import raw_pack
        data = raw_pack.frame_bytes(self.folder / self.row[field + "File"])
        size, tiles = self.row.get(field + "Bytes"), self.row.get(field + "Tiles")
        if size is not None and size != len(data) or \
                tiles is not None and len(data) >= 32 and tiles != _struct.unpack_from("<I", data, 20)[0]:
            raise ValueError(f"{self.row[field + 'File']} 与索引声明的大小或区块数不符")
        return data

    @property
    def gain(self):
        path = self._file("file", "主帧")
        return _lazy(self._key("layers", path), self._layers)[0]

    @property
    def emission(self):
        path = self._file("file", "主帧")
        return _lazy(self._key("layers", path), self._layers)[1]

    @property
    def interval(self):
        if not self._captured:
            return None
        path = self._file("referenceFile", "区间参考")
        return _lazy(self._key("reference", path, "reference"), self._reference)

    @property
    def stage(self):
        if not self._stage:
            return None
        path = self._file("stageFile", "阶段参考")
        return _lazy(self._key("stage", path, "stage"), self._stage_window)

    def _stage_window(self):
        return decode_fanref(self._payload("stage"), self.width, self.height, self.row, STAGE_MAGIC)

    def _layers(self):
        import pack_fan_operations
        emission, gain, _, _ = pack_fan_operations.decode_frame(self.folder / self.row["file"], self.row,
                                                                self.width, self.height)
        return gain.astype(np.float32), emission.astype(np.float32)

    def _reference(self):
        return decode_fanref(self._payload("reference"), self.width, self.height, self.row)


_CACHE = {}
_ORDER = []


def _lazy(key, load, keep=8):
    if key in _CACHE:
        return _CACHE[key]
    value = load()
    _CACHE[key] = value
    _ORDER.append(key)
    while len(_ORDER) > keep:
        _CACHE.pop(_ORDER.pop(0), None)
    return value


REF_MAGIC, STAGE_MAGIC, REF_EDGE = b"FANREF01", b"FANSTG01", 16
RULE_C_MODE = "rule_c_blended_full_target_rgba16f"
REF_TILE = 4 + REF_EDGE * REF_EDGE * 12


def decode_fanref(data, width, height, row=None, magic=REF_MAGIC):
    """FANREF01 / FANSTG01 tiles -> (before, after); untouched tiles are 0 in both (no change there)."""
    import struct
    if len(data) < 32:
        raise ValueError(f"truncated {magic.decode()} payload ({len(data)} bytes)")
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
    mode = record.get("stageMode")
    source = "rule_c" if mode == RULE_C_MODE else ("none" if not mode else "unknown")
    frames = [IndexFrame(path.parent, row, w, h, source) for row in record["frames"]]
    return (frames, record) if with_record else frames


def empty_mask(frames, record, size, tol=Tolerance()):
    """Change mask of an operator-designated empty sample, or None with the reason it is refused.

    The operator states that the sample was taken at the same camera position with the
    target effect stopped; the tool cannot verify that. It refuses the sample when a
    verifiable condition fails: target size, reference type (a stage window is needed),
    at least one usable frame, no selected draw in any frame."""
    if (record["fullTargetWidth"], record["fullTargetHeight"]) != size:
        return None, "指定空场样本的画面尺寸不同"
    if not record.get("stageMode"):
        return None, "指定空场样本没有阶段窗口"
    if record.get("stageMode") != RULE_C_MODE:
        return None, "指定空场样本的阶段窗口不是规则 C 观察窗口，不能作为空场样本"
    selected = [f.index for f in frames if f.row.get("referenceStatus") not in ("no_selection",)]
    if selected:
        return None, f"指定空场样本中有 {len(selected)} 帧出现了选中的绘制，不能作为空场样本"
    mask, used, rejected = np.zeros(size[::-1], bool), 0, 0
    for f in frames:
        # Same reading and validity rules as the compared take (S6d).
        try:
            pair = f.stage
        except READ_ERRORS:
            rejected += 1
            continue
        if pair is None:
            continue
        before, after = pair
        if getattr(f, "stage_nonfinite", False) or not (np.isfinite(before).all() and np.isfinite(after).all()):
            rejected += 1
            continue
        mask |= np.abs(after - before).max(axis=-1) > _limit(after, before, tol)
        used += 1
    if not used:
        return None, "指定空场样本没有可用的阶段窗口帧" + (f"（{rejected} 帧无法读取或含非有限值）" if rejected else "")
    return {"mask": mask, "tolerant": dilate(mask, 1), "frames": used, "pixels": int(mask.sum()),
            "checked": "尺寸、参考类型、有效帧、无选中绘制", "designated": True, "rejectedFrames": rejected}, ""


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
    cli.add_argument("--empty", type=Path,
                     help="index of a take the operator designates as the same camera position with the effect stopped")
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
            print(f"指定空场样本未采用：{why}；差异原因保持待定", file=sys.stderr)
    focus = [int(x) for x in args.focus.split(",") if x.strip()]
    summary, rows = compare_sequence(frames, focus=focus, empty=empty)
    write_report(frames, summary, rows, args.out, empty=empty)
    print(json.dumps({k: summary[k] for k in ("frames", "compared", "framesWithDifferences", "noReference",
                                              "referenceMissing")}, ensure_ascii=False))
    return 0


if __name__ == "__main__":
    sys.exit(main())
