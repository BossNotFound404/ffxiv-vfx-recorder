"""M1: 拍摄记录.json - what was shot and how, in the game's own metres.

One game unit is one metre; ranges, arenas and guides all use it. Pixels are only
the size of this particular picture. The plugin writes the raw state next to the
native index (<index>.shot.json); this turns it into the record of an export.

Ground coordinates: metres from the effect's origin on the horizontal plane through
it, x to the east and z to the south, as on the game's maps. Both directions between
the picture and the ground are 3x3 matrices for column vectors:

    [u, v, w] = pixelFromGround @ [x, z, 1]     pixel  = (u / w, v / w), w > 0 in front
    [a, b, c] = groundFromPixel @ [px, py, 1]   metres = (a / c, b / c)

Pixels count from the top left corner of the recorded picture. The mapping holds for
what lies on that plane; anything above it lands further away than it is.
"""
import hashlib
import json
import math
from pathlib import Path

import numpy as np

SCHEMA, RAW_SCHEMA = "vfx-shot/1", "vfx-shot-raw/1"
FILE, RAW_SUFFIX = "拍摄记录.json", ".shot.json"
FIXED_PIXELS = 0.5      # a camera that moves the picture less than this stands still
CHECK_PIXELS = 1.0      # agreement with the game's own projection
UNIFORM = 0.01          # the same scale everywhere, within 1%


def raw_path(index):
    return Path(index).with_name(Path(index).name + RAW_SUFFIX)


def read_raw(index, token):
    """The plugin's record of this take, or None: takes from before M1 have none."""
    try:
        raw = json.loads(raw_path(index).read_bytes())
    except (OSError, ValueError):
        return None
    if not isinstance(raw, dict) or raw.get("schema") != RAW_SCHEMA or raw.get("requestToken") != token or not raw.get("samples"):
        return None
    return raw


class Camera:
    """World (metres) to picture (pixels) with the game's row-vector view-projection.

    The game shifts the picture by a part of a pixel every frame for its anti-aliasing.
    A still camera therefore never has the same matrix twice; `steady` takes that out.
    """

    def __init__(self, sample, width, height, steady=True):
        self.matrix = np.asarray(sample["camera"]["viewProjection"], np.float64).reshape(4, 4)
        if not np.isfinite(self.matrix).all():
            raise ValueError("镜头矩阵无效。")
        if steady:
            # Right and up are at right angles to the view; what they have along it is the shift.
            along = self.matrix[:3, 3]
            for axis in (0, 1):
                self.matrix[:, axis] -= (self.matrix[:3, axis] @ along) / (along @ along) * self.matrix[:, 3]
        self.width, self.height = width, height
        # Clip x, y, w to homogeneous pixels.
        self.screen = np.array([[width / 2, 0, 0], [0, -height / 2, 0], [width / 2, height / 2, 1]])
        self.plane = self.matrix[:, [0, 1, 3]] @ self.screen          # 4x3: world row vector -> pixel row vector

    def pixels(self, points):
        """(n, 2) pixels and (n,) depth weight; a point behind the camera has a weight <= 0."""
        points = np.atleast_2d(np.asarray(points, np.float64))
        out = np.column_stack([points, np.ones(len(points))]) @ self.plane
        with np.errstate(divide="ignore", invalid="ignore"):
            return out[:, :2] / out[:, 2:], out[:, 2]

    def center(self):
        """Where the camera is: the one point without a place in the picture."""
        return np.linalg.solve(self.plane[:3].T, -self.plane[3])

    def forward(self):
        axis = self.plane[:3, 2]                                      # the weight grows along the view
        return axis / np.linalg.norm(axis)

    def ground(self, origin):
        """3x3 column-vector matrix from ground metres around `origin` to pixels."""
        x, y, z = origin
        return (np.array([[1, 0, 0, 0], [0, 0, 1, 0], [x, y, z, 1]], np.float64) @ self.plane).T


def _apply(matrix, point):
    a, b, c = matrix @ np.array([point[0], point[1], 1.0])
    return np.array([a / c, b / c])


def _scale(from_pixel, pixel):
    """Metres per pixel at a pixel: the largest and smallest direction."""
    step = 0.5
    dx = (_apply(from_pixel, (pixel[0] + step, pixel[1])) - _apply(from_pixel, (pixel[0] - step, pixel[1])))
    dy = (_apply(from_pixel, (pixel[0], pixel[1] + step)) - _apply(from_pixel, (pixel[0], pixel[1] - step)))
    return np.linalg.svd(np.column_stack([dx, dy]), compute_uv=False)


def _clean(value, digits=6):
    if isinstance(value, dict):
        return {k: _clean(v, digits) for k, v in value.items()}
    if isinstance(value, np.ndarray):
        value = value.tolist()
    if isinstance(value, (list, tuple)):
        return [_clean(v, digits) for v in value]
    if isinstance(value, (float, np.floating)):
        return float(f"{value:.{digits + 3}g}") if math.isfinite(value) else None
    return value


def _origin(spawn, sample):
    """Where the effect stands, and what says so."""
    player = sample["player"]
    effect = sample.get("effect")
    if spawn == "ground" and effect and None not in effect["position"] and math.dist(effect["position"], player["position"]) < 60:
        return effect["position"], None, "effect"
    if spawn == "target" and sample.get("end"):
        return sample["end"]["position"], sample["end"]["rotation"], "target"
    return player["position"], player["rotation"], "player"


def _link(sample):
    start, end = sample["player"], sample["end"]
    a, b = np.array(start["position"]), np.array(end["position"])
    flat = float(np.hypot(*(b - a)[[0, 2]]))
    return {"from": start["position"], "to": end["position"], "to_kind": end["kind"], "distance": float(np.linalg.norm(b - a)),
            "horizontalDistance": flat, "heightDifference": float(b[1] - a[1]), "hitboxRadii": [start["radius"], end["radius"]],
            "edgeToEdge": max(0.0, flat - start["radius"] - end["radius"])}


def build(index, capture, report):
    """The record of one export, or None when the take has no raw state."""
    raw = read_raw(index, capture.get("requestToken"))
    if raw is None:
        return None
    width, height = report["width"], report["height"]
    first, last = report["sourceRangeInclusive"]
    frames = capture["frames"][first:last + 1]
    samples = sorted(raw["samples"], key=lambda s: s["qpc"])
    times = np.array([s["qpc"] for s in samples])
    at = [max(0, int(np.searchsorted(times, f["qpc"], side="right")) - 1) for f in frames]
    visible = [i for i, f in enumerate(frames) if f["tileCount"]]
    # The effect may only exist from its first frame on.
    main = next((i for i in range(at[visible[0]] if visible else at[0], at[-1] + 1) if samples[i].get("effect") or samples[i].get("end")),
                at[visible[0]] if visible else at[0])
    sample, spawn = samples[main], raw["effect"].get("spawn")
    camera = Camera(sample, width, height)
    origin, heading, source = _origin(spawn, sample)
    center = camera.center()

    notes = []
    probes = [np.array(origin) + d for d in ((0, 0, 0), (3, 0, 0), (0, 0, 3), (-3, 0, 0), (0, 0, -3), (0, 2, 0))]
    base, weight = camera.pixels(probes)
    moved = 0.0
    for i in sorted(set(at)):
        now, _ = Camera(samples[i], width, height).pixels(probes)
        moved = max(moved, float(np.max(np.linalg.norm((now - base)[weight > 0], axis=1), initial=0.0)))
    fixed = moved < FIXED_PIXELS
    if not fixed:
        notes.append(f"录制时镜头动过，画面最多移动 {moved:.1f} 像素。换算关系只适用于特效出现的那一帧。")

    check = {"points": 0, "maxErrorPixels": None, "reliable": False}
    anchors, view = raw.get("anchors") or [], raw.get("viewport") or [0, 0]
    if anchors and view[0] and view[1]:
        # Taken with the first state; the window can be another size than the recorded picture.
        found, _ = Camera(samples[0], width, height, steady=False).pixels([a["world"] for a in anchors])
        told = np.array([a["screen"] for a in anchors]) * [width / view[0], height / view[1]]
        error = float(np.max(np.linalg.norm(found - told, axis=1)))
        check = {"points": len(anchors), "maxErrorPixels": error, "reliable": error <= CHECK_PIXELS}
    if not check["reliable"]:
        notes.append("镜头参数没有通过与游戏自身换算的核对，下面的米数不可靠。")

    to_pixel = camera.ground(origin)
    from_pixel = np.linalg.inv(to_pixel)
    corners = [(0, 0), (width, 0), (width, height), (0, height)]
    middle = [(0, height / 2), (width, height / 2), (width / 2, 0), (width / 2, height)]
    seen = lambda p: (to_pixel @ np.append(_apply(from_pixel, p), 1.0))[2] > 0
    ground = {"planeHeight": origin[1], "pixelFromGround": to_pixel / np.abs(to_pixel).max(), "groundFromPixel": from_pixel / np.abs(from_pixel).max(),
              "cornersMetres": None, "widthMetres": None, "heightMetres": None, "uniformScale": False}
    pixel, front = camera.pixels([origin])
    if front[0] > 0:
        largest, smallest = _scale(from_pixel, pixel[0])
        ground["atOrigin"] = {"pixel": pixel[0], "metresPerPixel": [largest, smallest], "pixelsPerMetre": [1 / largest, 1 / smallest]}
    if all(seen(p) for p in corners):
        ground["cornersMetres"] = [_apply(from_pixel, p) for p in corners]
        scales = np.concatenate([_scale(from_pixel, p) for p in corners + [(width / 2, height / 2)]])
        ground["uniformScale"] = bool(scales.max() / scales.min() < 1 + UNIFORM)
    else:
        notes.append("画面里能看到地平线，上方的部分没有对应的地面坐标。")
    if seen(middle[0]) and seen(middle[1]):
        ground["widthMetres"] = float(np.linalg.norm(_apply(from_pixel, middle[1]) - _apply(from_pixel, middle[0])))
    if seen(middle[2]) and seen(middle[3]):
        ground["heightMetres"] = float(np.linalg.norm(_apply(from_pixel, middle[3]) - _apply(from_pixel, middle[2])))

    # What the effect itself says goes before what was asked for. An area marker is one metre at 1.
    # Before M2d the state of an effect on a character was read as if it stood in the scene: not to be used.
    # A line is one metre long and one to each side at 1; its size is no single number.
    size, tall, across, seen_object = raw["effect"].get("size"), None, raw["effect"].get("width"), sample.get("effect") if spawn == "ground" else None
    length = size if across is not None else None
    if seen_object and None not in seen_object["scale"]:
        x, tall, z = seen_object["scale"]
        if across is None:
            size = x
        else:
            across, length = 2 * x, z
    if across is not None:
        size = None
    marker = any(i.get("sheet") == "Omen" for i in raw["effect"].get("ids") or [])

    forward = camera.forward()
    pitch = math.degrees(math.asin(max(-1.0, min(1.0, -forward[1]))))
    state = sample["camera"]
    record = {
        "schema": SCHEMA,
        "units": {"length": "metre (one game unit, 米)", "angle": "degree", "axes": "x east, y up, z south"},
        "effect": {**{k: raw["effect"].get(k) for k in ("path", "sha256", "spawn", "ids")}, "origin": origin,
                   "playedSize": size, "playedHeight": tall, "radiusMetres": size if marker else None,
                   "lengthMetres": length, "widthMetres": across,
                   "headingDegrees": None if heading is None else math.degrees(heading), "originFrom": source, "object": seen_object},
        "link": _link(sample) if spawn == "link" and sample.get("end") else None,
        "camera": {"fixed": fixed, "movedPixels": moved, "position": center, "fromOrigin": center - np.array(origin),
                   "heightAboveGround": float(center[1] - origin[1]), "forward": forward, "pitchDownDegrees": pitch,
                   "headingDegrees": math.degrees(math.atan2(forward[0], -forward[2])) % 360,
                   "verticalFovDegrees": None if state.get("fov") is None else math.degrees(state["fov"]),
                   "game": {k: state.get(k) for k in ("distance", "dirH", "dirV", "fov", "aspect", "near")},
                   "viewProjection": state["viewProjection"], "view": state["view"], "projection": state["projection"]},
        "picture": {"width": width, "height": height},
        "ground": ground,
        "check": check,
        "time": {"recordedAt": (report.get("label") or {}).get("recordedAt"), "fps": report["outputFps"], "frames": len(frames),
                 "firstVisibleFrame": visible[0] if visible else None, "lastVisibleFrame": visible[-1] if visible else None},
        "place": raw.get("place"),
        "source": {"nativeIndex": Path(index).name, "nativeIndexSha256": report["nativeIndexSha256"],
                   "rawSha256": hashlib.sha256(raw_path(index).read_bytes()).hexdigest()},
        "notes": notes,
    }
    record["summary"] = summary(record)
    return _clean(record)


def summary(record):
    """One line for people."""
    camera, ground, link = record["camera"], record["ground"], record["link"]
    pitch = camera["pitchDownDegrees"]
    steep = pitch > 85
    parts = [f"俯视（{pitch:.1f}°）" if steep else f"俯角 {pitch:.0f}°" if pitch >= 0 else f"仰角 {-pitch:.0f}°", f"镜头离地 {camera['heightAboveGround']:.1f} 米"]
    if ground["cornersMetres"] and steep:
        parts.append(f"画面覆盖{'' if ground['uniformScale'] else '约'} {ground['widthMetres']:.1f} × {ground['heightMetres']:.1f} 米")
    elif ground["widthMetres"]:
        parts.append(f"画面中部宽 {ground['widthMetres']:.1f} 米")
    if record["effect"]["radiusMetres"]:
        parts.append(f"范围半径 {record['effect']['radiusMetres']:g} 米")
    if record["effect"]["lengthMetres"]:
        parts.append(f"范围长 {record['effect']['lengthMetres']:g} × 宽 {record['effect']['widthMetres']:g} 米")
    if link:
        parts.append(f"连线 {link['distance']:.1f} 米")
    if not camera["fixed"]:
        parts.append("镜头动过")
    if not record["check"]["reliable"]:
        parts.append("米数不可靠")
    return " · ".join(parts)


def write(folder, record):
    (Path(folder) / FILE).write_text(json.dumps(record, ensure_ascii=False, indent=2, allow_nan=False) + "\n", encoding="utf-8")
