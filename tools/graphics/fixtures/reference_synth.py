"""Synthetic same-frame references with known answers (0.8.0-dev, S1 self-tests).

A small linear-RGB scene is drawn frame by frame as an ordered list of affine
draws (target = target * gain + emission), like the game's effect pass. Each
draw is marked selected or not. From that the generator derives exactly what
the native capture is meant to record:

  layers    the selected draws replayed on black and white plates
            (emission = result on black, gain = result on white - emission)
  interval  game RT0 before the first and after the last selected draw
  stage     game RT0 before the first and after the last draw of the effect stage

Scenarios then break one thing at a time so the comparison tool can be
checked against a known location, frame and expected verdict.
"""
from dataclasses import dataclass, field, replace

import numpy as np

from compare_reference import FrameInput

H, W = 48, 64


@dataclass
class Draw:
    name: str
    gain: np.ndarray
    emission: np.ndarray
    selected: bool = True


def disc(cx, cy, r):
    y, x = np.mgrid[0:H, 0:W]
    return ((x - cx) ** 2 + (y - cy) ** 2 <= r * r)


def rect(x0, y0, x1, y1):
    m = np.zeros((H, W), bool)
    m[y0:y1, x0:x1] = True
    return m


def layer(mask, gain=1.0, emission=(0, 0, 0)):
    g = np.ones((H, W, 3), np.float32)
    e = np.zeros((H, W, 3), np.float32)
    g[mask] = gain
    e[mask] = np.asarray(emission, np.float32)
    return g, e


def background():
    y, x = np.mgrid[0:H, 0:W].astype(np.float32)
    checker = (((x // 8) + (y // 8)) % 2) * 0.15
    base = np.stack([0.20 + 0.3 * x / W, 0.25 + 0.2 * y / H, 0.30 + 0.0 * x], axis=-1) + checker[..., None]
    return base.astype(np.float32)


FAN = disc(26, 24, 14)
GLOW = disc(40, 18, 6)          # overlaps the fan's right edge and extends past it
CORNER = rect(52, 36, 62, 46)   # unrelated scene animation, away from the fan
FRAMES = 12
GLOW_FRAME = 7


def dark_base():
    return Draw("dark_base", *layer(FAN, gain=0.35))


def fan_face(i):
    pulse = 0.10 + 0.04 * np.sin(i * 0.9)  # animated, so a one-frame shift is visible
    return Draw("fan_face", *layer(FAN, gain=0.9, emission=(pulse, 0.2, 0.5)))


def lightning(i):
    line = rect(14, 22 + (i % 3), 40, 24 + (i % 3)) & FAN
    return Draw("lightning", *layer(line, gain=1.0, emission=(0.8, 0.9, 1.0)))


def glow():
    return Draw("glow", *layer(GLOW, gain=1.0, emission=(1.5, 1.2, 0.6)))


def scene_animation(i):
    return Draw("scene", *layer(CORNER, gain=0.0, emission=(0.05 * (i % 4), 0.3, 0.1)), selected=False)


def standard_pass(i):
    draws = [dark_base(), fan_face(i), lightning(i)]
    if i == GLOW_FRAME:
        draws.append(glow())
    return draws


def apply(target, draws):
    out = target.copy()
    for d in draws:
        out = out * d.gain + d.emission
    return out


def simulate(passes, bg=None):
    """passes: list (per frame) of ordered draw lists. Returns FrameInput list as the capture would record it."""
    bg = background() if bg is None else bg
    frames = []
    for i, draws in enumerate(passes):
        selected = [d for d in draws if d.selected]
        black = np.zeros_like(bg)
        white = np.ones_like(bg)
        emission = apply(black, selected)
        gain = apply(white, selected) - emission
        stage = (bg, apply(bg, draws)) if draws else None
        interval = None
        if selected:
            first = next(k for k, d in enumerate(draws) if d.selected)
            last = max(k for k, d in enumerate(draws) if d.selected)
            before = apply(bg, draws[:first])
            interval = (before, apply(before, draws[first:last + 1]))
        frames.append(FrameInput(index=i, gain=gain, emission=emission, interval=interval, stage=stage))
    return frames


def without_stage(frames):
    return [replace(f, stage=None) for f in frames]


# --- scenarios ------------------------------------------------------------

def clean():
    return simulate([standard_pass(i) for i in range(FRAMES)])


def export_lost_dark_base():
    """The game draws the dark base as a selected draw, the layers lack it."""
    frames = clean()
    for f in frames:
        lost = simulate([[d for d in standard_pass(f.index) if d.name != "dark_base"]])[0]
        f.gain, f.emission = lost.gain, lost.emission
    return frames


def layers_lost_glow():
    """The glow is drawn and selected on GLOW_FRAME, but the layers of that frame lack it."""
    frames = clean()
    lost = simulate([[d for d in standard_pass(GLOW_FRAME) if d.name != "glow"]])[0]
    frames[GLOW_FRAME].gain, frames[GLOW_FRAME].emission = lost.gain, lost.emission
    return frames


def layers_one_frame_late():
    """Every frame carries the previous frame's layers."""
    frames = clean()
    layers = [(f.gain, f.emission) for f in frames]
    for i, f in enumerate(frames[1:], 1):
        f.gain, f.emission = layers[i - 1]
    return frames[1:]


def unselected_head_dark_base():
    """Order: dark base (not selected) -> fan face -> lightning."""
    passes = []
    for i in range(FRAMES):
        draws = standard_pass(i)
        draws[0] = replace(draws[0], selected=False)
        passes.append(draws)
    return simulate(passes)


def unselected_tail_glow():
    """The glow is the last draw of GLOW_FRAME and is not selected."""
    passes = []
    for i in range(FRAMES):
        draws = standard_pass(i)
        if i == GLOW_FRAME:
            draws[-1] = replace(draws[-1], selected=False)
        passes.append(draws)
    return simulate(passes)


def scene_between_selected():
    """An unrelated scene draw lands between the fan face and the lightning."""
    passes = []
    for i in range(FRAMES):
        draws = standard_pass(i)
        draws.insert(2, scene_animation(i))
        passes.append(draws)
    return simulate(passes)


def glow_only_unselected():
    """On GLOW_FRAME the only effect draw is an unselected glow."""
    passes = [standard_pass(i) for i in range(FRAMES)]
    passes[GLOW_FRAME] = [replace(glow(), selected=False)]
    return simulate(passes)


def export_clipped_multiply():
    """Recording is right; the exported Multiply lost its darkening (clipped to 1)."""
    frames = clean()
    for f in frames:
        f.exported = (np.maximum(f.gain, 1.0), f.emission.copy())
    return frames
