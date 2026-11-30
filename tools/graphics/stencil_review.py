"""Verify the captured output-merger state and both physical outputs of a single draw."""
from hashlib import sha256
import json
import struct

import numpy as np

from conditional_review import need

SCHEMA = "conditional-frozen-stencil-review-v1"


def exact(left, right):
    # JSON equality must distinguish boolean flags from integer state enumerations.
    return json.dumps(left, sort_keys=True) == json.dumps(right, sort_keys=True)


def verify_capture(packet, parsed, record, identity, post_size):
    depth = parsed["depth"]
    need(depth and depth["rawBytes"] == post_size and identity["stencilTestEnabled"] is True,
         "冻结前的完整深度模板与目标尺寸不符。")
    enabled, write_depth, depth_func, stencil, read_mask, write_mask = struct.unpack_from("<4IBB", packet, 472)
    need(enabled in (0, 1) and write_depth in (0, 1) and stencil == 1 and write_mask != 0,
         "包中的深度或模板状态无效。")
    fields = ("failOp", "depthFailOp", "passOp", "func")
    front = dict(zip(fields, struct.unpack_from("<4I", packet, 492)))
    back = dict(zip(fields, struct.unpack_from("<4I", packet, 508)))
    reference, = struct.unpack_from("<I", packet, 524)
    state = dict(depthTestEnabled=bool(enabled), depthWriteMask=write_depth, depthFunc=depth_func,
                 stencilTestEnabled=True, readMask=read_mask, writeMask=write_mask, reference=reference,
                 depthStencilViewFlags=identity["viewFlags"], front=front, back=back)
    need(type(record["stencilStateId"]) is int and record["stencilStateId"] > 0 and exact(record["stencilState"], state),
         "原生模板状态、写掩码、动态参考值或正反面操作与包不符。")
    plan = record["stencilPreflight"]
    numbers = ("inputCopiesQueued", "postBytes", "plannedStagingBytes", "plannedPacketUpperBytes")
    need(plan["complete"] is True and all(type(plan[key]) is int for key in numbers)
         and plan["inputCopiesQueued"] == parsed["inputCopies"] and plan["postBytes"] == post_size
         and plan["plannedStagingBytes"] >= parsed["minimumStagingBytes"]
         and plan["plannedPacketUpperBytes"] == len(packet) + parsed["depthTags"]
         and max(plan["plannedStagingBytes"], plan["plannedPacketUpperBytes"]) + post_size <= record["packetBudgetBytes"],
         "原生预算预检、实际复制数量或完整深度模板字节数不符。")
    # V1 stores the one-mip D24S8 surface as the final uncompressed texture in the parsed packet.
    pre = memoryview(packet)[-post_size:]
    return dict(stencilState=state, stencilStateId=record["stencilStateId"], stencilPreflight=plan,
                preDepthStencilSha256=sha256(pre).hexdigest())


def pixel_counts(before_color, after_color, before_surface, after_surface, write_mask):
    histogram = np.zeros(256, dtype=np.int64)
    before = np.frombuffer(before_surface, dtype="<u4")
    after = np.frombuffer(after_surface, dtype="<u4")
    for start in range(0, len(before), 262144):
        old = before[start:start + 262144]
        new = after[start:start + 262144]
        difference = old ^ new
        need(not np.any(difference & 0xFFFFFF), "写模板的绘制改动了深度值。")
        high = difference >> 24
        need(not np.any(high & (255 ^ write_mask)), "模板的变化超出原有写掩码。")
        changed_values = (new[high != 0] >> 24).astype(np.uint8)
        histogram += np.bincount(changed_values, minlength=256)
    color_a = np.frombuffer(before_color, dtype="<u2").reshape(-1, 4)
    color_b = np.frombuffer(after_color, dtype="<u2").reshape(-1, 4)
    changed_rgb = int(np.count_nonzero(np.any(color_a[:, :3] != color_b[:, :3], axis=1)))
    values = {str(i): int(count) for i, count in enumerate(histogram) if count}
    return changed_rgb, int(histogram.sum()), values


def verify_replay(data, source, meta, actual_post):
    post = data["postDepthStencil"]
    pre = memoryview(data["packet"])[-len(post):]
    state = source["stencilState"]
    need(actual_post == post and meta["status"] == "frozen_color_and_stencil_exact"
         and meta["mergeable"] is False and meta["sceneIndependence"] == "unverified" and meta["resetDraws"] == 2
         and meta["sequence"] == source["ordinal"] and all(meta[k] == v for k, v in source["crop"].items())
         and meta["capturedAdapterLuid"] == meta["replayAdapterLuid"] == source["adapterLuid"]
         and meta["comparedD24S8Bytes"] == len(post) and meta["comparedRGBABytes"] == len(data["after"])
         and exact(meta["stencilState"], state), "两次复位回放的模板状态、完整深度模板或原底比较不符。")
    changed_rgb, changed_stencil, histogram = pixel_counts(data["before"], data["after"], pre, post, state["writeMask"])
    need(exact(changed_rgb, source["nativeChangedRgb"]), "实际 RGB 像素变化数与采集记录不符。")
    counts = dict(changedRgb=changed_rgb, changedStencil=changed_stencil, changedDepth=0, newStencilValues=histogram)
    scalar_state = {k: state[k] for k in ("writeMask", "readMask", "reference", "depthStencilViewFlags")}
    need(all(exact(meta[k], v) for k, v in {**counts, **scalar_state}.items()),
         "回放记录的颜色、模板计数或参考值与原始字节不符。")
    return dict(schema=SCHEMA, status="conditional_on_frozen_stencil_inputs", mergeable=False,
                nativeDepthStencilComparedBytes=len(post), replayPostDepthStencilSha256=sha256(actual_post).hexdigest(),
                resetDraws=2, **counts, **scalar_state)


def main():
    from conditional_review import main as conditional_main
    return conditional_main(stencil=True)


if __name__ == "__main__":
    raise SystemExit(main())
