"""S1 self-tests for compare_reference.py with synthetic scenes of known answer.

Codex review (2026-12-06): keep remove-dark-base, remove-glow and one-frame
shift; add head/tail blind spots and unrelated scene draws; the report must
tell "a difference was detected" apart from "there is no evidence here".
"""
import json
from pathlib import Path
import shutil
import tempfile
import unittest

import numpy as np

import compare_reference as cr
import reference_synth as rs


def by_index(rows):
    return {r["index"]: r for r in rows}


def inside(box, mask):
    """box [x0, y0, x1, y1] lies within the bounding box of mask."""
    ref = cr.bbox(mask)
    return box is not None and ref[0] <= box[0] and ref[1] <= box[1] and box[2] <= ref[2] and box[3] <= ref[3]


class CleanTests(unittest.TestCase):
    def test_clean_sequence_has_no_difference(self):
        summary, rows = cr.compare_sequence(rs.clean())
        self.assertEqual(summary["framesWithDifferences"], [])
        self.assertTrue(all(r["verdict"] == "选中区间内未检出差异；特效阶段内未检出差异" for r in rows))
        self.assertEqual(summary["framesWithoutDifferences"], rs.FRAMES)
        self.assertEqual(summary["blindSpots"], [])

    def test_clean_without_stage_lists_the_blind_spot_not_a_difference(self):
        summary, rows = cr.compare_sequence(rs.without_stage(rs.clean()))
        self.assertEqual(summary["framesWithDifferences"], [])
        self.assertTrue(all(r["verdict"] == "选中区间内未检出差异；首尾未核对" for r in rows))
        self.assertEqual([g["what"] for g in summary["blindSpots"]], ["首尾盲区"])

    def test_half_float_rounding_is_tolerated(self):
        frames = rs.clean()
        for f in frames:
            f.gain = f.gain.astype(np.float16).astype(np.float32)
            f.emission = f.emission.astype(np.float16).astype(np.float32)
        summary, _ = cr.compare_sequence(frames)
        self.assertEqual(summary["framesWithDifferences"], [])


class RecordingDefectTests(unittest.TestCase):
    """Defects inside the selected interval: must be located exactly."""

    def test_lost_dark_base_is_a_mismatch_inside_the_fan_on_every_frame(self):
        summary, rows = cr.compare_sequence(rs.without_stage(rs.export_lost_dark_base()))
        self.assertEqual(summary["framesWithDifferences"], list(range(rs.FRAMES)))
        for row in rows:
            result = row["references"]["interval"]
            self.assertGreater(result["classes"]["mismatch"]["pixels"], 0)
            self.assertEqual(result["classes"]["missing"]["pixels"], 0)
            self.assertTrue(inside(result["classes"]["mismatch"]["bbox"], rs.FAN))
            self.assertEqual(row["causes"][0]["cause"], "原因待定")

    def test_lost_glow_is_found_on_its_frame_only(self):
        summary, rows = cr.compare_sequence(rs.layers_lost_glow())
        self.assertEqual(summary["framesWithDifferences"], [rs.GLOW_FRAME])
        result = by_index(rows)[rs.GLOW_FRAME]["references"]["interval"]
        glow_outside_fan = rs.GLOW & ~rs.FAN
        self.assertEqual(result["classes"]["missing"]["pixels"], int(glow_outside_fan.sum()))
        self.assertTrue(inside(result["classes"]["missing"]["bbox"], rs.GLOW))
        self.assertTrue(inside(result["classes"]["mismatch"]["bbox"], rs.GLOW & rs.FAN))
        self.assertEqual(summary["worst"][0], rs.GLOW_FRAME)

    def test_one_frame_late_layers_point_to_the_offset(self):
        frames = rs.layers_one_frame_late()
        summary, rows = cr.compare_sequence(frames)
        self.assertGreaterEqual(len(summary["framesWithDifferences"]), len(frames) - 2)
        self.assertEqual(summary["sequenceOffset"], 1)
        late = [c for r in rows for c in r["causes"] if c["cause"] == "疑似错帧"]
        self.assertTrue(late and all(c["offset"] == 1 for c in late))

    def test_export_loss_is_separated_from_recording(self):
        summary, rows = cr.compare_sequence(rs.export_clipped_multiply())
        self.assertEqual(summary["framesWithDifferences"], list(range(rs.FRAMES)))
        for row in rows:
            self.assertEqual(row["references"]["interval"]["badPixels"], 0)
            self.assertGreater(row["references"]["interval"]["exported"]["badPixels"], 0)
            self.assertTrue(row["verdict"].startswith("检测到差异：选中区间：导出文件检测到差异"), row["verdict"])
            self.assertEqual({c["cause"] for c in row["causes"]}, {"导出损失"})

    def test_affine_flag_is_evidence_for_a_blend_model_error(self):
        frames = rs.without_stage(rs.export_lost_dark_base())
        frames[3].affine_mismatch = True
        _, rows = cr.compare_sequence(frames)
        self.assertEqual(by_index(rows)[3]["causes"][0]["cause"], "疑似混合模型误差")
        self.assertEqual(by_index(rows)[4]["causes"][0]["cause"], "原因待定")


class BlindSpotTests(unittest.TestCase):
    """Draws outside the selection: the interval cannot see them, the stage can."""

    def test_unselected_head_dark_base(self):
        frames = rs.unselected_head_dark_base()
        summary, rows = cr.compare_sequence(rs.without_stage(frames))
        self.assertEqual(summary["framesWithDifferences"], [], "the interval must not claim an error it cannot see")
        self.assertEqual(summary["blindSpots"][0]["what"], "首尾盲区")
        self.assertEqual(summary["blindSpots"][0]["frames"], list(range(rs.FRAMES)))
        summary, rows = cr.compare_sequence(frames)
        self.assertEqual(summary["framesWithDifferences"], list(range(rs.FRAMES)))
        stage = rows[0]["references"]["stage"]
        self.assertEqual(rows[0]["references"]["interval"]["badPixels"], 0)
        self.assertTrue(inside(stage["classes"]["mismatch"]["bbox"], rs.FAN))
        self.assertEqual(rows[0]["verdict"], "检测到差异：选中区间内未检出差异；特效阶段内有未解释差异")

    def test_unselected_tail_glow(self):
        frames = rs.unselected_tail_glow()
        summary, _ = cr.compare_sequence(rs.without_stage(frames))
        self.assertEqual(summary["framesWithDifferences"], [])
        summary, rows = cr.compare_sequence(frames)
        self.assertEqual(summary["framesWithDifferences"], [rs.GLOW_FRAME])
        stage = by_index(rows)[rs.GLOW_FRAME]["references"]["stage"]
        self.assertTrue(inside(stage["classes"]["missing"]["bbox"], rs.GLOW))

    def test_unrelated_scene_between_selected_draws(self):
        frames = rs.scene_between_selected()
        summary, rows = cr.compare_sequence(rs.without_stage(frames))
        self.assertEqual(summary["framesWithDifferences"], list(range(rs.FRAMES)))
        for row in rows:
            result = row["references"]["interval"]
            self.assertEqual(result["classes"]["missing"]["bbox"], cr.bbox(rs.CORNER))
            self.assertEqual(result["regions"]["inside"]["badPixels"], 0)
            self.assertNotIn(row["causes"][0]["cause"], ("疑似错帧", "疑似混合模型误差"))

    def test_frame_with_only_an_unselected_glow(self):
        frames = rs.glow_only_unselected()
        summary, rows = cr.compare_sequence(rs.without_stage(frames))
        self.assertEqual(summary["noReference"], [rs.GLOW_FRAME])
        self.assertEqual(by_index(rows)[rs.GLOW_FRAME]["verdict"], "无参考（此帧没有选中的绘制，也没有阶段参考）")
        self.assertNotIn(rs.GLOW_FRAME, summary["framesWithDifferences"])
        self.assertIn("无参考帧", [g["what"] for g in summary["blindSpots"]])
        summary, rows = cr.compare_sequence(frames)
        self.assertIn(rs.GLOW_FRAME, summary["framesWithDifferences"])
        self.assertEqual(by_index(rows)[rs.GLOW_FRAME]["references"]["stage"]["classes"]["missing"]["pixels"],
                         int(rs.GLOW.sum()))


def rule_c(frames):
    """Mark synthetic stage windows as the recorder's rule C window."""
    for f in frames:
        f.stage_source = "rule_c"
        if f.stage is None and not f.stage_status:
            f.stage_status = "no_stage_draw"
    return frames


class ReferenceSourceTests(unittest.TestCase):
    """Codex 2026-12-12: verdicts name the observation scope; unobserved frames are never 'without differences'."""

    def test_rule_c_wording_without_and_with_differences(self):
        _, rows = cr.compare_sequence(rule_c(rs.clean()))
        self.assertTrue(all(r["verdict"] == "选中区间内未检出差异；规则 C 观察窗口内未检出差异" for r in rows))
        _, rows = cr.compare_sequence(rule_c(rs.unselected_tail_glow()))
        self.assertEqual(by_index(rows)[rs.GLOW_FRAME]["verdict"],
                         "检测到差异：选中区间内未检出差异；规则 C 观察窗口内有未解释差异")
        self.assertNotIn("一致", " ".join(r["verdict"] for r in rows))

    def test_four_combinations(self):
        frames = rule_c(rs.clean())[:4]
        frames[1].stage, frames[1].stage_status, frames[1].stage_reason = None, "skipped", "stage_sampled_out"
        frames[2].interval, frames[2].interval_status = None, "no_selection"
        frames[3].interval, frames[3].interval_status, frames[3].interval_reason = None, "skipped", "reference_queue_limit"
        frames[3].stage, frames[3].stage_status, frames[3].stage_reason = None, "skipped", "stage_queue_limit"
        summary, rows = cr.compare_sequence(frames)
        both, interval_only, stage_only, neither = rows
        self.assertEqual(set(both["references"]), {"interval", "stage"})
        self.assertEqual(interval_only["verdict"], "选中区间内未检出差异；规则 C 观察窗口：主动抽样跳过；首尾未核对")
        self.assertEqual(stage_only["verdict"], "规则 C 观察窗口内未检出差异；选中区间：无选中绘制")
        self.assertEqual(neither["status"], "reference_missing")
        self.assertEqual(summary["framesWithoutDifferences"], 3)
        self.assertEqual(summary["unobserved"], [3])
        self.assertEqual(summary["absentByReference"],
                         {"stage": {"主动抽样跳过": [1], "预算不足": [3]},
                          "interval": {"无选中绘制": [2], "预算不足": [3]}})

    def test_absence_reasons_are_kept_apart(self):
        cases = [("skipped", "reference_sampled_out", "主动抽样跳过"), ("skipped", "reference_queue_limit", "预算不足"),
                 ("skipped", "reference_disk_reserve", "预算不足"), ("no_selection", "", "无选中绘制"),
                 ("incomparable", "reference_multiple_targets", "多目标不可比"),
                 ("write_failed", "reference_publish_failed", "写入失败")]
        for status, reason, label in cases:
            self.assertEqual(cr.ABSENT_ZH[cr.absent_category(status, reason)], label, (status, reason))

    def test_glow_only_frame_is_compared_through_rule_c(self):
        frames = rule_c(rs.glow_only_unselected())
        frames[rs.GLOW_FRAME].interval_status = "no_selection"
        summary, rows = cr.compare_sequence(frames)
        row = by_index(rows)[rs.GLOW_FRAME]
        self.assertEqual(row["status"], "compared")
        self.assertNotIn("interval", row["references"])
        self.assertIn(rs.GLOW_FRAME, summary["framesWithDifferences"])
        self.assertTrue(row["verdict"].startswith("检测到差异：规则 C 观察窗口内有未解释差异"), row["verdict"])
        self.assertIn("选中区间：无选中绘制", row["verdict"])

    def test_incomparable_interval_does_not_hide_a_valid_stage(self):
        frames = rule_c(rs.clean())[:2]
        frames[0].interval, frames[0].interval_status = None, "incomparable"
        frames[0].interval_reason = "reference_multiple_targets"
        summary, rows = cr.compare_sequence(frames)
        self.assertEqual(rows[0]["status"], "compared")
        self.assertIn("选中区间：多目标不可比", rows[0]["verdict"])
        self.assertEqual(summary["incomparable"], [])

    def test_missing_stage_window_is_named_in_the_blind_spot(self):
        frames = rs.without_stage(rs.clean())
        frames[0].stage_status, frames[0].stage_reason = "incomparable", "stage_multiple_targets"
        summary, rows = cr.compare_sequence(frames)
        self.assertEqual(rows[0]["absent"]["stage"]["label"], "多目标不可比")
        gap = next(g for g in summary["blindSpots"] if g["what"] == "首尾盲区")
        self.assertIn("多目标不可比", gap["detail"])


class DesignatedEmptySampleTests(unittest.TestCase):
    """The operator designates the empty sample; overlaps are marked, raw differences stay."""

    CORNER_SAMPLE = {"mask": cr.dilate(rs.CORNER, 1), "frames": 4, "pixels": int(rs.CORNER.sum()),
                     "checked": "尺寸、参考类型、有效帧、无选中绘制", "designated": True}

    def test_without_a_sample_causes_stay_open(self):
        _, rows = cr.compare_sequence(rs.scene_between_selected())
        self.assertTrue(all(c["cause"] == "原因待定" for r in rows for c in r["causes"]))

    def test_overlap_is_marked_and_the_raw_difference_kept(self):
        frames = rs.scene_between_selected()
        plain, _ = cr.compare_sequence(frames)
        summary, rows = cr.compare_sequence(frames, empty=self.CORNER_SAMPLE)
        self.assertEqual(summary["framesWithDifferences"], plain["framesWithDifferences"])
        for row in rows:
            # Overlap is a location, not an attribution: the difference stays unexplained.
            self.assertEqual({c["cause"] for c in row["causes"]}, {"原因待定"})
            o = row["references"]["interval"]["emptyOverlap"]
            self.assertEqual(o["raw"], row["references"]["interval"]["badPixels"])
            self.assertEqual((o["overlap"], o["outside"]), (o["raw"], 0))
            self.assertTrue(row["verdict"].startswith("检测到差异："))
            self.assertIn("有未解释差异", row["verdict"])
            self.assertIn("与指定空场样本的变化区域重叠", row["verdict"])

    def test_partial_overlap_reports_three_counts(self):
        frames = rs.unselected_tail_glow()
        half = rs.GLOW.copy()
        xs = np.nonzero(rs.GLOW.any(axis=0))[0]
        half[:, : (xs.min() + xs.max()) // 2] = False
        sample = dict(self.CORNER_SAMPLE, mask=half)
        _, rows = cr.compare_sequence(frames, empty=sample)
        row = by_index(rows)[rs.GLOW_FRAME]
        o = row["references"]["stage"]["emptyOverlap"]
        self.assertTrue(0 < o["overlap"] < o["raw"] and o["outside"] == o["raw"] - o["overlap"])
        self.assertEqual([c["cause"] for c in row["causes"]], ["原因待定"])

    def test_a_glow_sample_wrongly_designated_does_not_erase_the_glow(self):
        """Counterexample: the 'empty' sample itself holds the unselected glow."""
        frames = rule_c(rs.glow_only_unselected())
        frames[rs.GLOW_FRAME].interval_status = "no_selection"
        wrong = dict(self.CORNER_SAMPLE, mask=cr.dilate(rs.GLOW, 1))
        summary, rows = cr.compare_sequence(frames, empty=wrong)
        row = by_index(rows)[rs.GLOW_FRAME]
        stage = row["references"]["stage"]
        self.assertIn(rs.GLOW_FRAME, summary["framesWithDifferences"])
        self.assertEqual(stage["classes"]["missing"]["pixels"], int(rs.GLOW.sum()))
        self.assertEqual(stage["emptyOverlap"]["raw"], int(rs.GLOW.sum()))

    def test_verifiable_conditions_refuse_a_sample(self):
        class Row:
            def __init__(self, status):
                self.row, self.index, self.stage = {"referenceStatus": status}, 0, None
        record = {"fullTargetWidth": rs.W, "fullTargetHeight": rs.H, "stageMode": cr.RULE_C_MODE}
        mask, why = cr.empty_mask([Row("captured")], record, (rs.W, rs.H))
        self.assertIsNone(mask)
        self.assertIn("选中的绘制", why)
        self.assertIsNone(cr.empty_mask([Row("no_selection")], dict(record, stageMode=None), (rs.W, rs.H))[0])
        self.assertIsNone(cr.empty_mask([Row("no_selection")], record, (rs.W + 1, rs.H))[0])
        self.assertIn("可用", cr.empty_mask([Row("no_selection")], record, (rs.W, rs.H))[1])
        # S6e: only a rule C window can serve as the empty sample.
        mask, why = cr.empty_mask([Row("no_selection")], dict(record, stageMode="other_stage_mode"), (rs.W, rs.H))
        self.assertIsNone(mask)
        self.assertIn("规则 C", why)


def encode_fanref(before, after, index, present, magic=b"FANREF01"):
    """Every tile of a full RGB pair as a .fanref / .fanstage payload (test helper)."""
    import struct
    h, w = before.shape[:2]
    e = cr.REF_EDGE
    tx, ty = -(-w // e), -(-h // e)
    pad = lambda a: np.pad(a, ((0, ty * e - h), (0, tx * e - w), (0, 0)))
    b = pad(before).reshape(ty, e, tx, e, 3).swapaxes(1, 2).astype(np.float16)
    a = pad(after).reshape(ty, e, tx, e, 3).swapaxes(1, 2).astype(np.float16)
    out = bytearray(magic + struct.pack("<6I", w, h, e, tx * ty, index, present))
    for y in range(ty):
        for x in range(tx):
            out += struct.pack("<I", y * tx + x) + np.concatenate([b[y, x], a[y, x]], axis=-1).tobytes()
    return bytes(out)


class InvalidReferenceTests(unittest.TestCase):
    """S6c: a damaged or non-finite window only removes that window; caches never cross takes."""

    def test_reference_cache_is_keyed_by_file(self):
        import tempfile
        folder = Path(tempfile.mkdtemp())
        one, two = rs.clean()[0].interval, rs.clean()[1].interval
        (folder / "a.fanref").write_bytes(encode_fanref(*one, index=0, present=10))
        (folder / "b.fanref").write_bytes(encode_fanref(two[0], two[1] + 0.5, index=0, present=20))
        rows = [{"index": 0, "present": p, "referenceStatus": "captured", "referenceFile": f, "file": "x.fanop"}
                for p, f in ((10, "a.fanref"), (20, "b.fanref"))]
        first = cr.IndexFrame(folder, rows[0], rs.W, rs.H).interval
        second = cr.IndexFrame(folder, rows[1], rs.W, rs.H).interval
        self.assertFalse(np.array_equal(first[1], second[1]), "the second take got the first take's frame 0")

    def test_nonfinite_window_is_not_counted_as_without_differences(self):
        frames = rule_c(rs.clean())[:2]
        before, after = frames[0].stage
        after = after.copy()
        after[0, 0, 0] = np.nan
        frames[0].stage = (before, after)
        summary, rows = cr.compare_sequence(frames)
        self.assertEqual(rows[0]["absent"]["stage"]["label"], "参考含非有限值")
        self.assertIn("interval", rows[0]["references"])
        self.assertNotIn("nan", json.dumps(rows, ensure_ascii=False).lower())
        frames = rule_c(rs.clean())[:1]
        frames[0].interval = None
        frames[0].interval_status = "no_selection"
        frames[0].stage_nonfinite = True
        summary, rows = cr.compare_sequence(frames)
        self.assertEqual(rows[0]["status"], "reference_missing")
        self.assertEqual(summary["framesWithoutDifferences"], 0)

    def test_unreadable_window_keeps_the_other_and_later_frames(self):
        class Broken(cr.FrameInput):
            @property
            def stage(self):
                raise OSError("stage file missing")

            @stage.setter
            def stage(self, value):
                pass
        frames = rule_c(rs.clean())[:3]
        f = frames[1]
        broken = Broken(index=f.index, gain=f.gain, emission=f.emission, interval=f.interval, stage=None)
        frames[1] = broken
        summary, rows = cr.compare_sequence(frames)
        self.assertEqual(rows[1]["absent"]["stage"]["label"], "参考文件无法读取")
        self.assertEqual(rows[1]["status"], "compared")
        self.assertEqual(rows[2]["status"], "compared")

    def test_truncated_and_corrupt_files_only_remove_their_window(self):
        import tempfile, zlib
        folder = Path(tempfile.mkdtemp())
        pair = rs.clean()[0].interval
        good = encode_fanref(*pair, index=0, present=10)
        (folder / "short.fanref").write_bytes(good[:20])          # right magic, truncated header
        row = {"index": 0, "present": 10, "referenceStatus": "captured", "referenceFile": "short.fanref", "file": "x"}
        with self.assertRaises(cr.READ_ERRORS):
            cr.IndexFrame(folder, row, rs.W, rs.H).interval
        row = {"index": 0, "present": 10, "referenceStatus": "captured", "file": "x"}   # captured, no file name
        with self.assertRaises(cr.READ_ERRORS):
            cr.IndexFrame(folder, row, rs.W, rs.H).interval
        self.assertTrue(issubclass(zlib.error, cr.READ_ERRORS))
        for bad in ("", 17, ["a.fanref"]):   # S6e: a file name must be a non-empty string
            row = {"index": 0, "present": 10, "referenceStatus": "captured", "referenceFile": bad, "file": "x"}
            with self.assertRaises(cr.READ_ERRORS):
                cr.IndexFrame(folder, row, rs.W, rs.H).interval

    def test_corrupt_fanpack_only_removes_its_window(self):
        """A reference read from a damaged .fanpack archive (S6e, M04): the deflate stream
        and the checksum are both checked; either failure removes only that window."""
        import tempfile, hashlib, raw_pack
        pair = rs.clean()[0].interval
        payload = encode_fanref(*pair, index=0, present=10)
        for damage in ("stream", "checksum"):
            folder = Path(tempfile.mkdtemp())
            name = "take.json.frame-0.fanref"
            blob = bytearray(raw_pack._encode(payload))
            if damage == "stream":
                blob[len(blob) // 2] ^= 0xFF
            entry = {"file": name, "offset": len(raw_pack.MAGIC), "length": len(blob), "bytes": len(payload),
                     "sha256": hashlib.sha256(payload if damage == "stream" else payload + b"x").hexdigest()}
            table = json.dumps({"schema": raw_pack.SCHEMA, "codec": raw_pack.CODEC, "frames": [entry]}).encode()
            body = raw_pack.MAGIC + bytes(blob)
            (folder / "take.json.fanpack").write_bytes(
                body + table + raw_pack.TAIL.pack(len(body), len(table), raw_pack.END))
            row = {"index": 0, "present": 10, "referenceStatus": "captured", "referenceFile": name, "file": "x"}
            frame = cr.IndexFrame(folder, row, rs.W, rs.H)
            with self.assertRaises(cr.READ_ERRORS, msg=damage):
                frame.interval
            frame._layers = lambda: (pair[1], pair[1])
            _, rows = cr.compare_sequence([frame])
            self.assertEqual(rows[0]["absent"]["interval"]["label"], "参考文件无法读取", damage)

    def _pack(self, folder, entries, table=None):
        """take.json.fanpack holding (name, payload) entries; `table` edits the decoded table."""
        import hashlib, raw_pack
        body, rows = raw_pack.MAGIC, []
        for name, payload in entries:
            blob = raw_pack._encode(payload)
            rows.append({"file": name, "offset": len(body), "length": len(blob), "bytes": len(payload),
                         "sha256": hashlib.sha256(payload).hexdigest()})
            body += blob
        value = {"schema": raw_pack.SCHEMA, "codec": raw_pack.CODEC, "frames": rows}
        data = json.dumps(table(value) if table else value).encode()
        (folder / "take.json.fanpack").write_bytes(body + data + raw_pack.TAIL.pack(len(body), len(data), raw_pack.END))

    def test_damaged_archive_table_is_a_read_error(self):
        """Valid JSON with a wrong structure never escapes as another exception (S6f)."""
        import tempfile
        pair = rs.clean()[0].interval
        payload = encode_fanref(*pair, index=0, present=10)
        name = "take.json.frame-0.fanref"
        row = {"index": 0, "present": 10, "referenceStatus": "captured", "referenceFile": name, "file": "x"}

        def entry(**changes):
            return lambda t: {**t, "frames": [{**t["frames"][0], **changes}]}
        damages = {"list": lambda t: [t], "text": lambda t: "x", "no frames": lambda t: {**t, "frames": None},
                   "row": lambda t: {**t, "frames": [3]}, "twice": lambda t: {**t, "frames": t["frames"] * 2},
                   "offset": entry(offset=-1), "offset type": entry(offset="8"), "length": entry(length=1 << 40),
                   "bytes": entry(bytes=True), "sha": entry(sha256=None), "file": entry(file=7)}
        for label, damage in damages.items():
            folder = Path(tempfile.mkdtemp())
            self._pack(folder, [(name, payload)], damage)
            frame = cr.IndexFrame(folder, row, rs.W, rs.H)
            with self.assertRaises(ValueError, msg=label):
                frame.interval
            frame._layers = lambda: (pair[1], pair[1])
            _, rows = cr.compare_sequence([frame])
            self.assertEqual(rows[0]["absent"]["interval"]["label"], "参考文件无法读取", label)

    def test_one_damaged_archived_window_leaves_the_others(self):
        import tempfile
        pair = rs.clean()[0].interval
        folder = Path(tempfile.mkdtemp())
        names = [f"take.json.frame-{i}.fanref" for i in range(3)]
        self._pack(folder, [(n, encode_fanref(*pair, index=i, present=10 + i)) for i, n in enumerate(names)],
                   lambda t: {**t, "frames": [{**e, "sha256": "0" * 64} if i == 1 else e
                                              for i, e in enumerate(t["frames"])]})
        frames = []
        for i, n in enumerate(names):
            frame = cr.IndexFrame(folder, {"index": i, "present": 10 + i, "referenceStatus": "captured",
                                           "referenceFile": n, "file": "x"}, rs.W, rs.H)
            frame._layers = lambda: (pair[1], pair[1])
            frames.append(frame)
        _, rows = cr.compare_sequence(frames)
        self.assertEqual([r["status"] for r in rows], ["compared", "reference_missing", "compared"])

    def test_replaced_payload_is_read_again(self):
        """Same path, frame, Present and size, other bytes: never the cached picture (S6f)."""
        import os, tempfile
        folder = Path(tempfile.mkdtemp())
        before, after = rs.clean()[0].interval
        row = {"index": 0, "present": 10, "referenceStatus": "captured", "referenceFile": "a.fanref", "file": "x"}
        path = folder / "a.fanref"
        path.write_bytes(encode_fanref(before, after, index=0, present=10))
        frame = cr.IndexFrame(folder, row, rs.W, rs.H)
        self.assertTrue(np.allclose(frame.interval[1], after, atol=2e-3))
        stat = path.stat()
        path.write_bytes(encode_fanref(before, after * 0.5, index=0, present=10))
        os.utime(path, ns=(stat.st_atime_ns, stat.st_mtime_ns + 1_000_000))
        self.assertTrue(np.allclose(frame.interval[1], after * 0.5, atol=2e-3))

    def test_payload_must_match_what_the_index_declares(self):
        import tempfile
        folder = Path(tempfile.mkdtemp())
        data = encode_fanref(*rs.clean()[0].interval, index=0, present=10)
        (folder / "a.fanref").write_bytes(data)
        row = {"index": 0, "present": 10, "referenceStatus": "captured", "referenceFile": "a.fanref", "file": "x",
               "referenceBytes": len(data), "referenceTiles": int.from_bytes(data[20:24], "little")}
        cr.IndexFrame(folder, row, rs.W, rs.H).interval
        for key in ("referenceBytes", "referenceTiles"):
            cr._CACHE.clear(); cr._ORDER.clear()
            with self.assertRaises(cr.READ_ERRORS, msg=key):
                cr.IndexFrame(folder, {**row, key: row[key] + 1}, rs.W, rs.H).interval

    def test_main_layers_are_read_once_per_comparison(self):
        """A main file that fails after the first read cannot interrupt the frame (S6f)."""
        import tempfile, zlib
        folder = Path(tempfile.mkdtemp())
        pair = rs.clean()[0].interval
        (folder / "a.fanref").write_bytes(encode_fanref(*pair, index=0, present=10))
        row = {"index": 0, "present": 10, "referenceStatus": "captured", "referenceFile": "a.fanref", "file": "x"}
        frame, calls = cr.IndexFrame(folder, row, rs.W, rs.H), {"n": 0}

        def layers():
            calls["n"] += 1
            if calls["n"] > 2:   # gain and emission of the first read
                raise zlib.error("stream damaged")
            return pair[1], pair[1]
        frame._layers = layers
        old_keep = cr._lazy.__defaults__
        try:
            cr._lazy.__defaults__ = (0,)
            _, rows = cr.compare_sequence([frame])
        finally:
            cr._lazy.__defaults__ = old_keep
        self.assertEqual(rows[0]["status"], "compared")
        self.assertIn("无法再次读取", rows[0]["causes"][0]["evidence"])

    def test_frame_without_reference_fields_is_missing_not_unselected(self):
        frame = cr.IndexFrame(Path("."), {"index": 0, "present": 10, "file": "x"}, rs.W, rs.H)
        frame._layers = lambda: (np.ones((rs.H, rs.W, 3)), np.zeros((rs.H, rs.W, 3)))
        row = cr.compare_frame(frame)
        self.assertEqual((row["status"], row["reason"]), ("reference_missing", "reference_fields_missing"))

    def test_cache_key_includes_target_size(self):
        import tempfile
        cr._CACHE.clear(); cr._ORDER.clear()
        folder = Path(tempfile.mkdtemp())
        pair = rs.clean()[0].interval
        (folder / "a.fanref").write_bytes(encode_fanref(*pair, index=0, present=10))
        row = {"index": 0, "present": 10, "referenceStatus": "captured", "referenceFile": "a.fanref", "file": "x"}
        cr.IndexFrame(folder, row, rs.W, rs.H).interval
        with self.assertRaises(cr.READ_ERRORS):   # another size must decode again, and the header disagrees
            cr.IndexFrame(folder, row, rs.W + 16, rs.H).interval

    def test_read_error_during_review_and_report_is_contained(self):
        """A file that becomes unreadable after the comparison (zlib.error from raw_pack)
        leaves the cause open and the picture out; the run still finishes (S6e, I04)."""
        import tempfile, zlib, raw_pack
        folder = Path(tempfile.mkdtemp())
        frames = rs.layers_lost_glow()
        glow = frames[rs.GLOW_FRAME]
        (folder / "g.fanref").write_bytes(encode_fanref(*glow.interval, index=glow.index, present=5))
        row = {"index": glow.index, "present": 5, "referenceStatus": "captured", "referenceFile": "g.fanref",
               "file": "x.fanop"}
        frame = cr.IndexFrame(folder, row, rs.W, rs.H)
        cr._CACHE.clear(); cr._ORDER.clear()
        frame._layers = lambda: (glow.gain, glow.emission)
        calls = {"n": 0}
        real = raw_pack.frame_bytes

        def flaky(path):
            calls["n"] += 1
            if calls["n"] > 1:
                raise zlib.error("stream damaged")
            return real(path)
        raw_pack.frame_bytes = flaky
        old_keep = cr._lazy.__defaults__
        try:
            cr._lazy.__defaults__ = (0,)   # nothing stays cached: every use reads again
            summary, rows = cr.compare_sequence([frame])
            self.assertTrue(rows[0]["references"]["interval"]["badPixels"])
            self.assertEqual(rows[0]["causes"][0]["cause"], "原因待定")
            self.assertIn("无法再次读取", rows[0]["causes"][0]["evidence"])
            out = Path(tempfile.mkdtemp())
            cr.write_report([frame], summary, rows, out)
            self.assertIn("图片无法生成", (out / "report.md").read_text(encoding="utf-8"))
        finally:
            raw_pack.frame_bytes = real
            cr._lazy.__defaults__ = old_keep

    def test_empty_sample_skips_unreadable_and_nonfinite_frames(self):
        class Bad:
            def __init__(self, index, stage, nonfinite=False):
                self.index, self.row, self._stage, self.stage_nonfinite = index, {"referenceStatus": "no_selection"}, stage, nonfinite
            @property
            def stage(self):
                if isinstance(self._stage, Exception):
                    raise self._stage
                return self._stage
        before, after = rs.clean()[0].stage
        nan = after.copy()
        nan[0, 0, 0] = np.nan
        frames = [Bad(0, OSError("gone")), Bad(1, (before, nan)), Bad(2, (before, after))]
        record = {"fullTargetWidth": rs.W, "fullTargetHeight": rs.H, "stageMode": cr.RULE_C_MODE}
        sample, why = cr.empty_mask(frames, record, (rs.W, rs.H))
        self.assertIsNotNone(sample, why)
        self.assertEqual((sample["frames"], sample["rejectedFrames"]), (1, 2))
        sample, why = cr.empty_mask(frames[:2], record, (rs.W, rs.H))
        self.assertIsNone(sample)
        self.assertIn("2 帧无法读取或含非有限值", why)

    def test_not_contained_stage_alone_is_incomparable(self):
        frames = rule_c(rs.clean())[:1]
        frames[0].interval, frames[0].interval_status = None, "no_selection"
        frames[0].stage, frames[0].stage_status = None, "incomparable"
        frames[0].stage_reason = "stage_does_not_contain_selection"
        summary, rows = cr.compare_sequence(frames)
        self.assertEqual(rows[0]["status"], "incomparable")
        self.assertEqual(rows[0]["absent"]["stage"]["label"], "阶段窗口未完整包含选中绘制")
        self.assertEqual(summary["incomparable"],
                         [{"index": 0, "present": rows[0]["present"], "reason": "stage_does_not_contain_selection"}])
        self.assertEqual(summary["framesWithoutDifferences"], 0)

    def test_new_native_reasons(self):
        for status, reason, label in [("skipped", "stage_readback_busy", "回读未及时完成（让路主帧）"),
                                      ("skipped", "stage_yields_to_interval", "预算不足"),
                                      ("skipped", "stage_memory_reclaimed", "预算不足"),
                                      ("skipped", "reference_memory_reclaimed", "预算不足"),
                                      ("incomparable", "stage_does_not_contain_selection", "阶段窗口未完整包含选中绘制"),
                                      ("skipped", "reference_pack_shader_failed", "参考初始化失败")]:
            self.assertEqual(cr.ABSENT_ZH[cr.absent_category(status, reason)], label)


class StatusAndOutputTests(unittest.TestCase):
    def test_incomparable_frame_is_counted_not_compared(self):
        frames = rs.layers_lost_glow()
        frames[rs.GLOW_FRAME].comparable = False
        frames[rs.GLOW_FRAME].reason = "after 来自另一个渲染目标"
        summary, rows = cr.compare_sequence(frames)
        self.assertEqual(summary["incomparable"],
                         [{"index": rs.GLOW_FRAME, "present": None, "reason": "after 来自另一个渲染目标"}])
        self.assertEqual(summary["framesWithDifferences"], [])
        self.assertEqual(by_index(rows)[rs.GLOW_FRAME]["verdict"], "不可比")

    def test_dropped_reference_is_counted_with_the_recorder_reason(self):
        frames = rs.layers_lost_glow()
        frames[rs.GLOW_FRAME].interval = frames[rs.GLOW_FRAME].stage = None
        frames[rs.GLOW_FRAME].missing = "reference_queue_limit"
        frames[rs.GLOW_FRAME].present = 1234
        summary, rows = cr.compare_sequence(frames)
        self.assertEqual(summary["referenceMissing"],
                         [{"index": rs.GLOW_FRAME, "present": 1234, "reason": "reference_queue_limit"}])
        self.assertEqual(by_index(rows)[rs.GLOW_FRAME]["verdict"], "缺参考（reference_queue_limit）")
        self.assertNotIn(rs.GLOW_FRAME, summary["framesWithDifferences"])
        self.assertNotIn(rs.GLOW_FRAME, summary["noReference"])
        self.assertIn("缺参考帧", [g["what"] for g in summary["blindSpots"]])

    def test_fanref_payload_round_trip(self):
        import struct
        w, h = 40, 20                              # 3 x 2 tiles, the last column and row partial
        before = np.zeros((h, w, 3), np.float32)
        after = np.zeros_like(before)
        payload = b""
        for tile, value in ((1, 0.25), (5, 2.0)):  # (16..32, 0..16) and (32..40, 16..20)
            rgb = np.zeros((16, 16, 6), np.float16)
            rgb[..., :3], rgb[..., 3:] = value, value * 2
            payload += struct.pack("<I", tile) + rgb.tobytes()
            tx, ty = tile % 3, tile // 3
            ys, xs = slice(ty * 16, min(h, ty * 16 + 16)), slice(tx * 16, min(w, tx * 16 + 16))
            before[ys, xs], after[ys, xs] = value, value * 2
        data = b"FANREF01" + struct.pack("<6I", w, h, 16, 2, 7, 4242) + payload
        b, a = cr.decode_fanref(data, w, h, {"index": 7, "present": 4242})
        self.assertTrue(np.array_equal(b, before) and np.array_equal(a, after))
        with self.assertRaises(ValueError):
            cr.decode_fanref(data, w, h, {"index": 8, "present": 4242})
        with self.assertRaises(ValueError):
            cr.decode_fanref(data[:-2], w, h)

    def test_focus_lists_two_frames_either_side(self):
        summary, _ = cr.compare_sequence(rs.layers_lost_glow(), focus=[rs.GLOW_FRAME])
        self.assertEqual([r["index"] for r in summary["focus"]], list(range(rs.GLOW_FRAME - 2, rs.GLOW_FRAME + 3)))

    def test_cli_round_trip_writes_report_and_triptych(self):
        tmp = Path(tempfile.mkdtemp())
        self.addCleanup(shutil.rmtree, tmp, ignore_errors=True)
        frames = rs.without_stage(rs.layers_lost_glow())
        (tmp / "in").mkdir()
        for f in frames:
            cr.save_npz(tmp / "in" / f"frame-{f.index:06}.npz", f)
        self.assertEqual(cr.main(["--npz-dir", str(tmp / "in"), "--out", str(tmp / "out"), "--focus", str(rs.GLOW_FRAME)]), 0)
        summary = json.loads((tmp / "out" / "summary.json").read_text(encoding="utf-8"))
        self.assertEqual(summary["framesWithDifferences"], [rs.GLOW_FRAME])
        png = tmp / "out" / f"frame-{rs.GLOW_FRAME:06}-interval.png"
        self.assertTrue(png.is_file())
        from PIL import Image
        with Image.open(png) as image:
            self.assertEqual(image.size, (3 * rs.W, rs.H))
        report = (tmp / "out" / "report.md").read_text(encoding="utf-8")
        self.assertIn("未录到的变化", report)
        self.assertIn("首尾盲区", report)


if __name__ == "__main__":
    unittest.main()
