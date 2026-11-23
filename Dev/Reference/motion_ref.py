"""Reference for Stage 4 (Sparky.Motion): the PLANNING half, i.e. which keyframes each move writes.

No editor, no engine: every function takes plain numbers (clip-local seconds, base values read from the clip, fps) and returns
plain data. ScriptPanel/Api/MotionMath.cs mirrors this file line by line; test_motion_ref.py pins the numbers, and
Dev/SelfTests/MotionRecipesSelfTest.cs checks the C# against the same numbers. Change the maths HERE first, then in C#.
"""
from __future__ import annotations

import math
from dataclasses import dataclass, field
from typing import Optional

MIN_FRAMES = 2          # the shortest segment the engine can key (Animate needs at least one frame between two keys)
DIRECTIONS = {"left": (-1.0, 0.0), "right": (1.0, 0.0), "top": (0.0, -1.0), "up": (0.0, -1.0), "bottom": (0.0, 1.0), "down": (0.0, 1.0)}
STAGGER_ORDERS = ("forward", "reverse", "center", "edges")


class MotionError(ValueError):
    pass


def frames(seconds: float, fps: float) -> int:
    """Seconds to whole frames, rounded like ApiUtil.ToFrames (banker's rounding in both Python and .NET)."""
    return int(round(seconds * fps))


@dataclass
class Move:
    """One eased move of one parameter: Animate(param, t0, from, t1, to, ease) on the effect. Times are seconds from the START OF THE CLIP."""
    effect: str
    param: str
    t0: float
    start: list
    t1: float
    end: list
    ease: str


@dataclass
class SetValue:
    """A plain value written once (not animated)."""
    effect: str
    param: str
    values: list


@dataclass
class Run:
    """A polyline of keys written in one go with straight lines between them (the shake)."""
    effect: str
    param: str
    times: list
    values: list


@dataclass
class Plan:
    moves: list = field(default_factory=list)
    sets: list = field(default_factory=list)
    runs: list = field(default_factory=list)


def _min_seconds(fps: float) -> float:
    return MIN_FRAMES / fps


def _check_duration(name: str, duration: float, fps: float, frames_needed: int = MIN_FRAMES) -> None:
    if not math.isfinite(duration) or duration * fps < frames_needed - 1e-9:
        raise MotionError(f"{name}: a duration of {duration:g}s is too short, it needs at least {frames_needed} frames ({frames_needed / fps:.3f}s at {fps:g} fps).")


def _check_base(name: str, base: list, n: int = 3) -> None:
    if len(base) != n or not all(math.isfinite(v) for v in base):
        raise MotionError(f"{name}: internal error, the base value needs {n} finite numbers.")


# ------------------------------------------------------------------ punch in

def punch_in(base_scale: list, at: float, amount: float, duration: float, settle: bool, fps: float) -> Plan:
    """Scale jumps from the base to base * amount and (settle) comes back. 30 % of the time for the hit (outExpo), the rest to settle (inOutCubic)."""
    _check_base("PunchIn", base_scale)
    if not math.isfinite(amount) or amount <= 0:
        raise MotionError("PunchIn: amount is a factor above 0 (1.15 = 15 % bigger).")
    peak = [v * amount for v in base_scale]
    plan = Plan()
    if not settle:
        _check_duration("PunchIn", duration, fps)
        plan.moves.append(Move("transform", "scale", at, list(base_scale), at + duration, peak, "outExpo"))
        return plan
    _check_duration("PunchIn", duration, fps, 2 * MIN_FRAMES)
    up = min(max(_min_seconds(fps), 0.3 * duration), duration - _min_seconds(fps))
    plan.moves.append(Move("transform", "scale", at, list(base_scale), at + up, peak, "outExpo"))
    plan.moves.append(Move("transform", "scale", at + up, peak, at + duration, list(base_scale), "inOutCubic"))
    return plan


# ------------------------------------------------------------------ pop / slam

def pop_in(base_scale: list, base_opacity: float, at: float, duration: float, fps: float) -> Plan:
    """Scale 0 -> base with an overshoot (outBack) while the opacity fades up in the first 40 % of the time."""
    _check_base("PopIn", base_scale)
    _check_duration("PopIn", duration, fps)
    fade = max(_min_seconds(fps), 0.4 * duration)
    plan = Plan()
    plan.moves.append(Move("transform", "scale", at, [0.0, 0.0, 0.0], at + duration, list(base_scale), "outBack"))
    plan.moves.append(Move("opacity", "opacity", at, [0.0], at + fade, [base_opacity], "outQuad"))
    return plan


def slam_in(base_scale: list, base_opacity: float, at: float, from_factor: float, duration: float, fps: float) -> Plan:
    """Starts big (base * from_factor) and slams down to the base with outExpo; the opacity is up after 2 frames."""
    _check_base("SlamIn", base_scale)
    _check_duration("SlamIn", duration, fps)
    if not math.isfinite(from_factor) or from_factor <= 0:
        raise MotionError("SlamIn: from is a factor above 0 (1.6 = starts 60 % bigger).")
    plan = Plan()
    plan.moves.append(Move("transform", "scale", at, [v * from_factor for v in base_scale], at + duration, list(base_scale), "outExpo"))
    plan.moves.append(Move("opacity", "opacity", at, [0.0], at + min(duration, _min_seconds(fps)), [base_opacity], "linear"))
    return plan


# ------------------------------------------------------------------ slide / whip

def _direction(name: str, direction: str):
    key = "".join(c for c in (direction or "").lower() if c.isalpha())
    if key not in DIRECTIONS:
        raise MotionError(f"{name}: unknown direction '{direction}'. Use left, right, top or bottom: it is where the clip comes FROM (in) or goes TO (out).")
    return DIRECTIONS[key]


def slide(entering: bool, base_pos: list, at: float, duration: float, direction: str, distance: float, ease: Optional[str], fps: float) -> Plan:
    """Position moves between base and base + distance (percent of the canvas) toward the named side. In: from the side to the base; out: the other way."""
    name = "SlideIn" if entering else "SlideOut"
    _check_base(name, base_pos)
    _check_duration(name, duration, fps)
    if not math.isfinite(distance) or distance <= 0:
        raise MotionError(f"{name}: distance is a percent of the picture size above 0 (110 = fully off screen).")
    dx, dy = _direction(name, direction)
    off = [base_pos[0] + dx * distance, base_pos[1] + dy * distance, base_pos[2]]
    chosen = ease or ("outCubic" if entering else "inCubic")
    plan = Plan()
    if entering:
        plan.moves.append(Move("transform", "position", at, off, at + duration, list(base_pos), chosen))
    else:
        plan.moves.append(Move("transform", "position", at, list(base_pos), at + duration, off, chosen))
    return plan


def whip_pan(entering: bool, base_pos: list, at: float, duration: float, direction: str, distance: float, blur: float, fps: float) -> Plan:
    """A very fast slide (outExpo in, inExpo out) with a directional motion blur that is strongest while it moves."""
    name = "WhipPan"
    plan = slide(entering, base_pos, at, duration, direction, distance, "outExpo" if entering else "inExpo", fps)
    if not math.isfinite(blur) or blur < 0 or blur > 100:
        raise MotionError("WhipPan: blur is 0 to 100 (40 = a strong smear, 0 = none).")
    if blur > 0:
        dx, _ = _direction(name, direction)
        plan.sets.append(SetValue("motionblur", "angle", [0.0 if dx != 0.0 else 90.0]))
        ease = "outExpo" if entering else "inExpo"
        if entering:
            plan.moves.append(Move("motionblur", "amount", at, [blur], at + duration, [0.0], ease))
        else:
            plan.moves.append(Move("motionblur", "amount", at, [0.0], at + duration, [blur], ease))
    return plan


# ------------------------------------------------------------------ shake

class Rng:
    """Tiny deterministic generator (32-bit LCG), the same numbers in C# and Python so a shake is repeatable."""

    def __init__(self, seed: int, index: int):
        self.s = (seed * 2654435761 + index * 40503 + 12345) & 0xFFFFFFFF

    def next(self) -> float:
        self.s = (self.s * 1664525 + 1013904223) & 0xFFFFFFFF
        return ((self.s >> 8) / 16777216.0) * 2.0 - 1.0     # -1 .. just under 1


def shake_plan(base_pos: list, base_rot: list, t: float, duration: float, amount: float, rotate: float, seed: int, index: int,
               fps: float, clip_duration: float, next_gap: Optional[float]) -> Optional[Plan]:
    """One hit: a key on the base at the beat, the full hit one frame later, then a rattle every 2 frames, back and forth, fading with (1 - u)^2,
    and a last key exactly on the base at the end. The hit is cut short by the next beat and by the end of the clip.
    Returns None when less than 4 frames are left (a hit needs the base key, one hit and the end key)."""
    _check_base("ShakeOnBeats", base_pos)
    _check_base("ShakeOnBeats", base_rot)
    d = duration
    if next_gap is not None:
        d = min(d, next_gap)
    d = min(d, clip_duration - t)
    total = frames(d, fps)
    if total < 2 * MIN_FRAMES:
        return None
    f0 = frames(t, fps)
    n = (total - 1) // 2                      # hits, at f0 + 1, f0 + 3, f0 + 5 ...
    rng = Rng(seed, index)
    times = [f0 / fps]
    pos = [list(base_pos)]
    rot = [list(base_rot)]
    for i in range(1, n + 1):
        u = (i - 1) / n
        env = (1.0 - u) * (1.0 - u)
        dx = rng.next()
        dy = rng.next()
        r = rng.next()
        length = math.hypot(dx, dy)
        if length < 1e-3:
            dx, dy, length = 1.0, 0.0, 1.0
        dx /= length
        dy /= length
        sign = 1.0 if i % 2 == 1 else -1.0
        pos.append([base_pos[0] + sign * amount * env * dx, base_pos[1] + sign * amount * env * dy, base_pos[2]])
        rot.append([base_rot[0], base_rot[1], base_rot[2] + sign * rotate * env * r])
        times.append((f0 + 2 * i - 1) / fps)
    times.append((f0 + total) / fps)
    pos.append(list(base_pos))
    rot.append(list(base_rot))
    plan = Plan()
    plan.runs.append(Run("transform", "position", times, pos))
    if rotate > 0:
        plan.runs.append(Run("transform", "rotation", list(times), rot))
    return plan


# ------------------------------------------------------------------ flash

def flash(at: float, duration: float, rgb_linear: list, peak: float, fps: float) -> Plan:
    """A coloured flash: the Solid Color effect's alpha goes 0 -> peak in 2 frames, then fades back to 0 (outQuad)."""
    _check_duration("FlashCut", duration, fps, 2 * MIN_FRAMES)
    if not math.isfinite(peak) or peak <= 0 or peak > 1:
        raise MotionError("FlashCut: peak is how strong the flash gets, above 0 and at most 1.")
    attack = _min_seconds(fps)
    r, g, b = rgb_linear[0], rgb_linear[1], rgb_linear[2]
    plan = Plan()
    plan.moves.append(Move("solidcolor", "color", at, [r, g, b, 0.0], at + attack, [r, g, b, peak], "linear"))
    plan.moves.append(Move("solidcolor", "color", at + attack, [r, g, b, peak], at + duration, [r, g, b, 0.0], "outQuad"))
    return plan


# ------------------------------------------------------------------ speed ramp

def ramp_plan(duration: float, speed: float, steps: int, fps: float):
    """Pieces of equal SOURCE length with speeds that follow a smooth dip (or rise) to `speed` in the middle: factor = 1 + (speed - 1) * sin^2(pi * u).
    Returns (steps, factors). Every piece is at least 3 frames long on the timeline before it changes speed, so steps may come out lower than asked."""
    if not math.isfinite(speed) or speed <= 0:
        raise MotionError("SpeedRamp: speed is a factor above 0 (0.25 = quarter speed in the middle, 2 = twice as fast).")
    if steps < 3 or steps > 12:
        raise MotionError("SpeedRamp: steps is 3 to 12.")
    steps = min(steps, int(duration * fps // 3))
    if steps < 3:
        raise MotionError(f"SpeedRamp: {duration:g}s is too short for a ramp at {fps:g} fps (it needs at least 9 frames).")
    factors = []
    for i in range(steps):
        u = (i + 0.5) / steps
        bell = math.sin(math.pi * u) ** 2
        factors.append(1.0 + (speed - 1.0) * bell)
    return steps, factors


def ramp_bounds(at: float, duration: float, steps: int):
    return [at + duration * i / steps for i in range(steps + 1)]


def ramp_timeline_length(duration: float, factors: list) -> float:
    """How long the ramp section takes on the timeline afterwards (everything behind it moves by the difference)."""
    steps = len(factors)
    return sum((duration / steps) / f for f in factors)


# ------------------------------------------------------------------ stagger / words

def stagger_ranks(count: int, order: str) -> list:
    if count < 0:
        raise MotionError("Stagger: count cannot be negative.")
    key = "".join(c for c in (order or "").lower() if c.isalpha())
    if key == "forward":
        return list(range(count))
    if key == "reverse":
        return [count - 1 - i for i in range(count)]
    if key in ("center", "edges"):
        mid = (count - 1) / 2.0
        by_distance = sorted(range(count), key=lambda i: (abs(i - mid), i))
        rank = [0] * count
        for r, i in enumerate(by_distance):
            rank[i] = r if key == "center" else count - 1 - r
        return rank
    raise MotionError(f"Stagger: unknown order '{order}'. Use {', '.join(STAGGER_ORDERS)}.")


def stagger_times(count: int, start: float, step: float, order: str) -> list:
    if not math.isfinite(step) or step < 0:
        raise MotionError("Stagger: step is the delay between two clips in seconds (0 or more).")
    return [start + r * step for r in stagger_ranks(count, order)]


def word_slots(times: list, end: float, fps: float):
    """(word index, start, duration) for KineticWords: a word is on screen from its time to the next one (the last until `end`). Slots under 3 frames are dropped."""
    if len(times) == 0:
        raise MotionError("KineticWords: give at least one time.")
    for i in range(1, len(times)):
        if not times[i] > times[i - 1]:
            raise MotionError("KineticWords: the times have to be increasing.")
    if not end > times[-1]:
        raise MotionError("KineticWords: end has to be after the last time.")
    slots = []
    for i, s in enumerate(times):
        e = times[i + 1] if i + 1 < len(times) else end
        if (e - s) * fps >= 3 - 1e-9:
            slots.append((i, s, e - s))
    return slots
