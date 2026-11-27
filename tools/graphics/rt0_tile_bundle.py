"""Read the lossless, per-frame RT0 plane storage used by native fan captures."""

from contextlib import contextmanager
from hashlib import sha256
from struct import Struct

from inspect_scene_buffers import member


MAGIC = b"FANRT001"
HEADER = Struct("<8sI")
PLANE = Struct("<6I")
UINT32 = Struct("<I")
TILE = 32
PIXEL_BYTES = 8
MAX_DRAWS = 12
FILE_KEYS = ("beforeFile", "afterFile")
MAX_PLANE_BYTES = 512 * 512 * PIXEL_BYTES + (1 + (512 // TILE) ** 2) * UINT32.size
MAX_BUNDLE_BYTES = HEADER.size + 2 * MAX_DRAWS * (PLANE.size + MAX_PLANE_BYTES)
FULL_FRAME_LIMIT = 704 << 20


def valid_extent(cap, extent):
    w, h = cap["width"], cap["height"]
    if type(w) is not int or type(h) is not int or min(w, h) < 1:
        return False
    if extent == "full_target":
        return (max(w, h) <= 2560 and w * h <= 2560 * 1440
                and (cap.get("x"), cap.get("y"), cap.get("targetWidth"), cap.get("targetHeight"))
                == (0, 0, w, h))
    return extent == "center_crop" and max(w, h) <= 512


def bundle_member(report, name):
    expected = report.with_suffix(".rt0tiles")
    if name != expected.name:
        raise ValueError("RT0 tile bundle must name the capture report's own sidecar.")
    path = member(report.parent, name)
    if path != expected:
        raise ValueError("RT0 tile bundle aliases a different file.")
    return path


def hash_bundle(path, extent="center_crop"):
    if member(path.parent, path.name) != path:
        raise ValueError("RT0 tile bundle aliases a different file.")
    hasher = sha256()
    size = 0
    with path.open("rb") as stream:
        for chunk in iter(lambda: stream.read(1 << 20), b""):
            size += len(chunk)
            if size > (FULL_FRAME_LIMIT if extent == "full_target" else MAX_BUNDLE_BYTES):
                raise ValueError("RT0 tile bundle exceeds the maximum per-frame size.")
            hasher.update(chunk)
    return hasher.hexdigest()


def expected_planes(report, record):
    events = record["events"]
    if not isinstance(events, list) or not 0 < len(events) <= MAX_DRAWS:
        raise ValueError("Invalid draw count in bundled RT0 report.")
    previous = 0
    for event in events:
        sequence = event["sequence"]
        cap = event["pixelCapture"]
        width, height = cap["width"], cap["height"]
        if (type(sequence) is not int or not previous < sequence <= 0xFFFFFFFF
                or not valid_extent(cap, record.get("captureExtent", "center_crop"))
                or cap["layout"] != "rgba16f" or type(cap["rowBytes"]) is not int
                or cap["rowBytes"] != width * PIXEL_BYTES):
            raise ValueError("Invalid draw ordinal or FP16 plane geometry in bundled RT0 report.")
        previous = sequence
        for side, key in enumerate(FILE_KEYS):
            label = ("before", "after")[side]
            name = f"{report.name}.draw-{sequence}.{label}.rgba16f"
            if cap[key] != name:
                raise ValueError("Bundled RT0 plane must use its draw's native logical filename.")
            yield name, (sequence, side, width, height)


def tile_grid(width, height):
    return (width + TILE - 1) // TILE, (height + TILE - 1) // TILE


def decode_tiles(payload, previous, width, height):
    tiles_x, tiles_y = tile_grid(width, height)
    tile_count = tiles_x * tiles_y
    changed, = UINT32.unpack_from(payload)
    if changed > tile_count:
        raise ValueError("RT0 tile bundle has too many changed tiles.")
    if not changed and len(payload) == UINT32.size:
        return previous
    pixels = bytearray(previous)
    cursor = UINT32.size
    last = -1
    view = memoryview(payload)
    for _ in range(changed):
        if cursor + UINT32.size > len(payload):
            raise ValueError("RT0 tile bundle is missing a changed tile index.")
        index, = UINT32.unpack_from(payload, cursor)
        cursor += UINT32.size
        if not last < index < tile_count:
            raise ValueError("RT0 tile indexes must be unique, increasing and within the plane.")
        last = index
        row, col = divmod(index, tiles_x)
        x, y = col * TILE, row * TILE
        stride = min(TILE, width - x) * PIXEL_BYTES
        rows = min(TILE, height - y)
        if cursor + rows * stride > len(payload):
            raise ValueError("RT0 tile bundle is missing a changed tile's pixel bytes.")
        for row in range(y, y + rows):
            start = (row * width + x) * PIXEL_BYTES
            pixels[start:start + stride] = view[cursor:cursor + stride]
            cursor += stride
    if cursor != len(payload):
        raise ValueError("RT0 tile payload has unexpected extra bytes.")
    return bytes(pixels)


class _TilePlanes:
    def __init__(self, stream, expected):
        self.stream = stream
        self.hasher = sha256()
        self.planes = self.decode(expected)

    def read_exact(self, size):
        data = self.stream.read(size)
        if len(data) != size:
            raise ValueError("RT0 tile bundle ended before a complete plane was stored.")
        self.hasher.update(data)
        return data

    def decode(self, expected):
        magic, count = HEADER.unpack(self.read_exact(HEADER.size))
        if magic != MAGIC or count != len(expected):
            raise ValueError("RT0 tile bundle header or plane count differs from the frame report.")
        previous_shape = None
        previous = None
        for name, identity in expected:
            sequence, side, width, height, mode, size = PLANE.unpack(self.read_exact(PLANE.size))
            if (sequence, side, width, height) != identity:
                raise ValueError(f"RT0 tile bundle plane identity or dimensions differ from {name}.")
            shape = width, height
            raw_size = width * height * PIXEL_BYTES
            if mode == 0:
                if size != raw_size:
                    raise ValueError("Invalid raw plane size in RT0 tile bundle.")
                previous = self.read_exact(size)
            elif mode == 1:
                if previous_shape != shape:
                    raise ValueError("RT0 delta has no preceding plane of the same dimensions.")
                tiles_x, tiles_y = tile_grid(width, height)
                if not UINT32.size <= size <= raw_size + (1 + tiles_x * tiles_y) * UINT32.size:
                    raise ValueError("Invalid delta plane size in RT0 tile bundle.")
                previous = decode_tiles(self.read_exact(size), previous, width, height)
            else:
                raise ValueError("Unsupported mode in RT0 tile bundle.")
            previous_shape = shape
            yield name, previous
        if self.stream.read(1):
            raise ValueError("RT0 tile bundle has trailing bytes.")

    def read(self, name):
        for filename, data in self.planes:
            if filename == name:
                return data
        raise ValueError(f"Missing or out-of-order RT0 bundle plane: {name}.")


@contextmanager
def open_rt0_tiles(report, record):
    """Open one decoder, retaining only its latest decoded plane between reads."""
    if "rt0TileBundle" not in record:
        yield None
        return
    path = bundle_member(report, record["rt0TileBundle"])
    expected = list(expected_planes(report, record))
    with path.open("rb") as stream:
        decoder = _TilePlanes(stream, expected)
        yield decoder
        # Also check any planes a caller did not need and reject trailing bytes.
        for _ in decoder.planes:
            pass


def read_rt0_bytes(folder, capture, key, tiles=None):
    name = capture[key]
    if tiles is not None:
        return name, tiles.read(name)
    path = member(folder, name)
    if path.stat().st_size != capture["width"] * capture["height"] * PIXEL_BYTES:
        raise ValueError(f"Incomplete FP16 plane: {name}.")
    return path.name, path.read_bytes()
