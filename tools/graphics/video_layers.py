"""Encode the Multiply and Add layers as ordinary videos (0.7).

Measured in the 0.7 colour research (see docs/开发记录/通用录制-0.7.md): composited in
display values as  background * Multiply + Add,  two ordinary RGB videos are
indistinguishable from the EXR layers in After Effects, Premiere and DaVinci.
A single video with an alpha channel cannot carry pure emission (Add where
Multiply is 1), so the layers always stay two files.

The encoder settings below are the ones that passed the user's side-by-side
tests. They are deliberately fixed: do not change quality, chroma format,
colour matrix or range without repeating those tests.
"""
import os
from pathlib import Path
import re
import shutil
import subprocess
import tempfile

import numpy as np

# Input: 16-bit RGB, values = layer value clipped to [0, 1]. No transfer
# function is applied; the layers are display values (R1 recipe, 0.7 research).
INPUT_PIX_FMT = "rgb48le"
SCALE = "scale=out_color_matrix=bt709:out_range=tv"
TAGS = ("-colorspace", "bt709", "-color_primaries", "bt709", "-color_trc", "bt709")

# LOCKED. Passed the user's AE comparison on 2026-11-30 (half-room cleave and
# ground fire, bright map): libx264 veryfast CRF 14, 8-bit 4:2:0, BT.709 limited range.
H264_ARGS = ("-c:v", "libx264", "-preset", "veryfast", "-crf", "14", "-pix_fmt", "yuv420p",
             "-movflags", "+faststart")
# LOCKED. ProRes 4444 dual video, 10-bit 4:4:4: p99 error 0 against the EXR layers.
PRORES_ARGS = ("-c:v", "prores_ks", "-profile:v", "4", "-pix_fmt", "yuv444p10le")

VIDEO_FORMATS = {
    "h264": {"extension": "mp4", "args": H264_ARGS, "label": "H.264 双视频"},
    "prores": {"extension": "mov", "args": PRORES_ARGS, "label": "ProRes 4444 双视频"},
}
ALL_FORMATS = ("exr", "h264", "prores")
VIDEO_FOLDER = "03-video"


def video_paths(fmt, name=None):
    """Relative paths of the two layers; S9 exports put the recording's name in front."""
    ext = VIDEO_FORMATS[fmt]["extension"]
    prefix = f"{name}_" if name else ""
    return {"multiply": f"{VIDEO_FOLDER}/{prefix}multiply.{ext}", "add": f"{VIDEO_FOLDER}/{prefix}add.{ext}"}


def encode_command(ffmpeg, fmt, width, height, fps, output):
    """The complete ffmpeg command line for one layer (rawvideo on stdin)."""
    return [str(ffmpeg), "-hide_banner", "-nostdin", "-v", "error", "-y",
            "-f", "rawvideo", "-pix_fmt", INPUT_PIX_FMT, "-s", f"{width}x{height}", "-r", str(fps), "-i", "-",
            "-vf", SCALE, *VIDEO_FORMATS[fmt]["args"], *TAGS, str(output)]


def parse_formats(text):
    formats = [f.strip().lower() for f in str(text).split(",") if f.strip()]
    if not formats or len(set(formats)) != len(formats) or any(f not in ALL_FORMATS for f in formats):
        raise ValueError(f"导出格式应为 {', '.join(ALL_FORMATS)} 中的一个或多个，用逗号分隔。")
    return [f for f in ALL_FORMATS if f in formats]


def _candidates():
    found = shutil.which("ffmpeg")
    if found:
        yield Path(found)
    if os.name != "nt":
        return
    roots = [os.environ.get(name) for name in ("ProgramFiles", "ProgramFiles(x86)", "LOCALAPPDATA", "USERPROFILE",
                                                "ChocolateyInstall")]
    roots += [f"{letter}:\\" for letter in "CDEF"]
    patterns = ("ffmpeg*/bin/ffmpeg.exe", "ffmpeg/bin/ffmpeg.exe", "Program Files/ffmpeg*/bin/ffmpeg.exe",
                "Program Files (x86)/ffmpeg*/bin/ffmpeg.exe", "scoop/apps/ffmpeg/current/bin/ffmpeg.exe",
                "Microsoft/WinGet/Packages/*FFmpeg*/*/bin/ffmpeg.exe", "bin/ffmpeg.exe")
    for root in roots:
        if not root:
            continue
        base = Path(root)
        for pattern in patterns:
            try:
                yield from sorted(base.glob(pattern), reverse=True)
            except OSError:
                continue


def ffmpeg_version(path):
    try:
        run = subprocess.run([str(path), "-hide_banner", "-version"], capture_output=True, timeout=20,
                             creationflags=getattr(subprocess, "CREATE_NO_WINDOW", 0))
    except (OSError, subprocess.SubprocessError):
        return None
    first = run.stdout.decode("utf-8", "replace").splitlines()[:1]
    if run.returncode != 0 or not first or not first[0].startswith("ffmpeg version"):
        return None
    return first[0].split(" Copyright")[0].strip()


def find_ffmpeg(explicit=None):
    """Return (path, version) of a working ffmpeg, or (None, reason)."""
    if explicit:
        path = Path(explicit)
        if path.is_dir():
            path = path / ("ffmpeg.exe" if os.name == "nt" else "ffmpeg")
        version = ffmpeg_version(path) if path.is_file() else None
        return (path, version) if version else (None, f"指定的 ffmpeg 不可用：{explicit}")
    seen = set()
    for path in _candidates():
        key = str(path).lower()
        if key in seen or not path.is_file():
            continue
        seen.add(key)
        version = ffmpeg_version(path)
        if version:
            return path, version
    return None, "没有找到 ffmpeg。请在面板里填写 ffmpeg.exe 的位置。"


def quantize(values):
    """Layer values (..., 3) -> little-endian 16-bit RGB, clipped to [0, 1]."""
    data = np.clip(np.asarray(values, np.float32), 0.0, 1.0)  # always a new array
    data *= 65535.0
    data += 0.5
    return data.astype("<u2")


def to_rgb48(values):
    """Layer values (H, W, 3) -> little-endian 16-bit RGB bytes, clipped to [0, 1]."""
    return quantize(values).tobytes()


def out_of_range(data):
    """How many pixels (float32, (..., 3)) have a channel above 1, and how many one below 0."""
    # Whole-array max/min are fast; per-pixel counts only when something is out of range.
    above = below = 0
    if data.size and data.max() > 1:
        above = int(np.count_nonzero(np.maximum(np.maximum(data[..., 0], data[..., 1]), data[..., 2]) > 1))
    if data.size and data.min() < 0:
        below = int(np.count_nonzero(np.minimum(np.minimum(data[..., 0], data[..., 1]), data[..., 2]) < 0))
    return above, below


class LayerVideo:
    """One layer written through an ffmpeg pipe. Errors surface on close()."""

    def __init__(self, ffmpeg, fmt, width, height, fps, output):
        self.output, self.frames = Path(output), 0
        self.output.parent.mkdir(parents=True, exist_ok=True)
        self.log = tempfile.TemporaryFile()
        self.process = subprocess.Popen(encode_command(ffmpeg, fmt, width, height, fps, self.output),
                                        stdin=subprocess.PIPE, stdout=subprocess.DEVNULL, stderr=self.log,
                                        creationflags=getattr(subprocess, "CREATE_NO_WINDOW", 0))

    def write(self, payload, repeat=1):
        try:
            for _ in range(repeat):
                self.process.stdin.write(payload)
                self.frames += 1
        except OSError as error:
            raise ValueError(f"视频编码中断：{self.output.name}。{self._error()}") from error

    def _error(self):
        self.log.seek(0)
        return self.log.read()[-2000:].decode("utf-8", "replace").strip()

    def close(self):
        try:
            if self.process.stdin and not self.process.stdin.closed:
                self.process.stdin.close()
        except OSError:
            pass
        code = self.process.wait()
        message = self._error()
        self.log.close()
        if code != 0:
            raise ValueError(f"视频编码失败：{self.output.name}。{message}")

    def abort(self):
        try:
            self.process.kill()
        except OSError:
            pass
        try:
            self.process.wait(timeout=10)
        except subprocess.SubprocessError:
            pass
        try:
            self.process.stdin.close()
        except OSError:
            pass
        self.log.close()


def count_frames(ffmpeg, path):
    """Decode the whole file and return its video frame count."""
    run = subprocess.run([str(ffmpeg), "-hide_banner", "-nostdin", "-v", "error", "-i", str(path), "-map", "0:v:0",
                          "-f", "null", "-", "-progress", "pipe:1"], capture_output=True, timeout=600,
                         creationflags=getattr(subprocess, "CREATE_NO_WINDOW", 0))
    if run.returncode != 0:
        raise ValueError(f"视频无法解码：{Path(path).name}。{run.stderr.decode('utf-8', 'replace')[-500:]}")
    frames = re.findall(rb"^frame=(\d+)", run.stdout, re.M)
    if not frames:
        raise ValueError(f"无法读取视频帧数：{Path(path).name}")
    return int(frames[-1])


class LayerVideos:
    """The Multiply/Add pair for every requested video format."""

    def __init__(self, ffmpeg, formats, width, height, fps, folder, name=None):
        self.ffmpeg, self.formats, self.folder, self.name = Path(ffmpeg), list(formats), Path(folder), name
        self.writers = {}
        self.clipped = {"multiplyAbove1": 0, "multiplyBelow0": 0, "addAbove1": 0, "addBelow0": 0}
        try:
            for fmt in self.formats:
                for layer, rel in video_paths(fmt, name).items():
                    self.writers[(fmt, layer)] = LayerVideo(self.ffmpeg, fmt, width, height, fps, self.folder / rel)
        except Exception:
            self.abort()
            raise

    def write(self, multiply, add, repeat):
        if repeat <= 0:
            return
        layers = {}
        for name, values in (("multiply", multiply), ("add", add)):
            # float32 once: numpy compares half floats without SIMD, which made 0.7.0-dev export slow.
            data = np.asarray(values, np.float32)
            layers[name] = to_rgb48(data), out_of_range(data)
        self.write_ready(layers, repeat)

    def write_ready(self, layers, repeat):
        """layers: name -> (16-bit picture, pixels out of range), prepared by the caller."""
        if repeat <= 0:
            return
        for name, (_, (above, below)) in layers.items():
            self.clipped[name + "Above1"] += above
            self.clipped[name + "Below0"] += below
        for (fmt, layer), writer in self.writers.items():
            writer.write(layers[layer][0], repeat)

    def close(self, expected_frames):
        errors = []
        for writer in self.writers.values():
            try:
                writer.close()
            except ValueError as error:
                errors.append(str(error))
        if errors:
            raise ValueError("；".join(errors))
        summary = {}
        for fmt in self.formats:
            files = video_paths(fmt, self.name)
            for layer, rel in files.items():
                frames = count_frames(self.ffmpeg, self.folder / rel)
                if frames != expected_frames:
                    raise ValueError(f"{rel} 只有 {frames} 帧，应为 {expected_frames} 帧。")
            summary[fmt] = {"files": files, "frames": expected_frames,
                            "bytes": sum((self.folder / rel).stat().st_size for rel in files.values()),
                            "encoder": list(VIDEO_FORMATS[fmt]["args"]) + [SCALE] + list(TAGS)}
        return summary

    def abort(self):
        for writer in self.writers.values():
            writer.abort()
