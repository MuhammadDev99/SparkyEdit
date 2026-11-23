"""Run: python test_motion_ref.py   (pure Python, no packages). Prints the golden numbers the C# self-test uses with --golden."""
import math
import sys

import motion_ref as m

FPS = 30.0
fails = 0


def check(name, cond):
    global fails
    if not cond:
        fails += 1
        print("FAIL:", name)


def raises(fn):
    try:
        fn()
    except m.MotionError:
        return True
    return False


def near(a, b, tol=1e-9):
    return abs(a - b) <= tol


# ---- punch in
p = m.punch_in([100, 100, 100], 2.0, 1.15, 0.25, True, FPS)
check("punch: two moves", len(p.moves) == 2)
a, b = p.moves
check("punch: starts at the base", a.start == [100, 100, 100] and near(a.t0, 2.0))
check("punch: peak is base * amount", all(near(v, 115.0) for v in a.end))
check("punch: contiguous", near(a.t1, b.t0) and b.start == a.end)
check("punch: returns to exactly the base", b.end == [100, 100, 100] and near(b.t1, 2.25))
check("punch: hit then settle eases", a.ease == "outExpo" and b.ease == "inOutCubic")
check("punch: hit is 30 percent", near(a.t1 - a.t0, 0.075))
check("punch: hit is at least 2 frames", (a.t1 - a.t0) * FPS >= 2 - 1e-9)
q = m.punch_in([50, 80, 100], 0.0, 2.0, 0.5, False, FPS)
check("punch no settle: one move, stays", len(q.moves) == 1 and q.moves[0].end == [100, 160, 200])
check("punch: too short", raises(lambda: m.punch_in([100] * 3, 0, 1.2, 0.1, True, FPS)))
check("punch: bad amount", raises(lambda: m.punch_in([100] * 3, 0, 0, 0.3, True, FPS)))
tiny = m.punch_in([100] * 3, 0, 1.2, 4 / FPS, True, FPS)
check("punch: 4 frames still has 2 + 2", len(tiny.moves) == 2 and near(tiny.moves[0].t1, 2 / FPS))

# ---- pop / slam
p = m.pop_in([100, 100, 100], 80.0, 1.0, 0.4, FPS)
sc, op = p.moves
check("pop: scale 0 to base with overshoot", sc.start == [0, 0, 0] and sc.end == [100, 100, 100] and sc.ease == "outBack")
check("pop: opacity 0 to base in 40 percent", op.start == [0.0] and op.end == [80.0] and near(op.t1 - op.t0, 0.16) and op.ease == "outQuad")
check("pop: spans the duration", near(sc.t1, 1.4))
s = m.slam_in([100, 100, 100], 100.0, 0.0, 1.6, 0.2, FPS)
check("slam: starts 60 percent bigger", s.moves[0].start == [160, 160, 160] and s.moves[0].end == [100, 100, 100] and s.moves[0].ease == "outExpo")
check("slam: opacity up in 2 frames", near(s.moves[1].t1, 2 / FPS))

# ---- slide / whip
p = m.slide(True, [0, 0, 0], 0.0, 0.5, "left", 110, None, FPS)
mv = p.moves[0]
check("slide in from left", mv.start == [-110, 0, 0] and mv.end == [0, 0, 0] and mv.ease == "outCubic")
p = m.slide(False, [5, 10, 0], 1.0, 0.5, "Bottom", 110, None, FPS)
mv = p.moves[0]
check("slide out to bottom (y is down)", mv.start == [5, 10, 0] and mv.end == [5, 120, 0] and mv.ease == "inCubic")
check("slide: aliases", m.slide(True, [0, 0, 0], 0, 0.3, "up", 100, None, FPS).moves[0].start == [0, -100, 0])
check("slide: custom ease", m.slide(True, [0, 0, 0], 0, 0.3, "right", 100, "outBack", FPS).moves[0].ease == "outBack")
check("slide: bad direction names the options", raises(lambda: m.slide(True, [0, 0, 0], 0, 0.3, "sideways", 100, None, FPS)))
check("slide: bad distance", raises(lambda: m.slide(True, [0, 0, 0], 0, 0.3, "left", 0, None, FPS)))
w = m.whip_pan(True, [0, 0, 0], 0.0, 0.3, "right", 110, 40, FPS)
check("whip in: expo slide + blur 40 -> 0", w.moves[0].ease == "outExpo" and w.moves[1].start == [40] and w.moves[1].end == [0.0])
check("whip: horizontal angle 0", w.sets[0].values == [0.0] and w.sets[0].param == "angle")
w = m.whip_pan(False, [0, 0, 0], 0.0, 0.3, "top", 110, 40, FPS)
check("whip out: inExpo + blur 0 -> 40, vertical angle 90", w.moves[0].ease == "inExpo" and w.moves[1].end == [40] and w.sets[0].values == [90.0])
check("whip: no blur, no blur moves", len(m.whip_pan(True, [0, 0, 0], 0, 0.3, "left", 110, 0, FPS).moves) == 1)
check("whip: blur range", raises(lambda: m.whip_pan(True, [0, 0, 0], 0, 0.3, "left", 110, 150, FPS)))

# ---- shake
base_p, base_r = [10.0, -5.0, 0.0], [0.0, 0.0, 3.0]
sh = m.shake_plan(base_p, base_r, 1.0, 0.2, 1.5, 0.8, 1, 0, FPS, 10.0, None)
run = sh.runs[0]
n_expected = (m.frames(0.2, FPS) - 1) // 2
check("shake: key count (base, hits, end)", len(run.times) == n_expected + 2)
check("shake: starts and ends exactly on the base", run.values[0] == base_p and run.values[-1] == base_p)
check("shake: first hit one frame after the beat", near((run.times[1] - run.times[0]) * FPS, 1.0, 1e-6))
check("shake: then a hit every 2 frames", all(near((run.times[i + 1] - run.times[i]) * FPS, 2.0, 1e-6) for i in range(1, len(run.times) - 2)))
check("shake: first hit has the full amount", near(math.hypot(run.values[1][0] - base_p[0], run.values[1][1] - base_p[1]), 1.5))
check("shake: ends at t + duration", near(run.times[-1], 1.2))
check("shake: offsets within the envelope", all(
    math.hypot(run.values[i][0] - base_p[0], run.values[i][1] - base_p[1]) <= 1.5 * (1 - (i - 1) / n_expected) ** 2 + 1e-9 for i in range(1, n_expected + 1)))
check("shake: z of position untouched", all(v[2] == 0.0 for v in run.values))
check("shake: rotation run on z only", len(sh.runs) == 2 and all(v[0] == 0 and v[1] == 0 for v in sh.runs[1].values) and sh.runs[1].values[-1] == base_r)
check("shake: rotate 0 gives no rotation run", len(m.shake_plan(base_p, base_r, 1.0, 0.2, 1.5, 0, 1, 0, FPS, 10.0, None).runs) == 1)
again = m.shake_plan(base_p, base_r, 1.0, 0.2, 1.5, 0.8, 1, 0, FPS, 10.0, None)
check("shake: same seed, same shake", again.runs[0].values == run.values)
other = m.shake_plan(base_p, base_r, 1.0, 0.2, 1.5, 0.8, 2, 0, FPS, 10.0, None)
check("shake: other seed, other shake", other.runs[0].values != run.values)
beat2 = m.shake_plan(base_p, base_r, 1.0, 0.2, 1.5, 0.8, 1, 1, FPS, 10.0, None)
check("shake: other beat index, other shake", beat2.runs[0].values != run.values)
cut = m.shake_plan(base_p, base_r, 1.0, 0.2, 1.5, 0, 1, 0, FPS, 10.0, 5 / FPS)
check("shake: cut short by the next beat", near(cut.runs[0].times[-1], 1.0 + 5 / FPS))
check("shake: next beat 3 frames away skips", m.shake_plan(base_p, base_r, 1.0, 0.2, 1.5, 0, 1, 0, FPS, 10.0, 3 / FPS) is None)
check("shake: cut short by the clip end", near(m.shake_plan(base_p, base_r, 1.0, 0.2, 1.5, 0, 1, 0, FPS, 1.0 + 6 / FPS, None).runs[0].times[-1], 1.0 + 6 / FPS))
check("shake: under 4 frames left is skipped", m.shake_plan(base_p, base_r, 1.0, 0.2, 1.5, 0, 1, 0, FPS, 1.0 + 3 / FPS, None) is None)
check("shake: rng is stable", near(m.Rng(1, 0).next(), m.Rng(1, 0).next()))

# ---- flash
f = m.flash(2.0, 0.2, [1, 1, 1], 1.0, FPS)
up, down = f.moves
check("flash: alpha 0 -> 1 in 2 frames, rgb constant", up.start == [1, 1, 1, 0.0] and up.end == [1, 1, 1, 1.0] and near(up.t1 - up.t0, 2 / FPS))
check("flash: fades out to 0 at the duration", down.end == [1, 1, 1, 0.0] and near(down.t1, 2.2) and down.ease == "outQuad")
check("flash: too short", raises(lambda: m.flash(0, 0.05, [1, 1, 1], 1.0, FPS)))
check("flash: bad peak", raises(lambda: m.flash(0, 0.2, [1, 1, 1], 1.5, FPS)))

# ---- speed ramp
steps, factors = m.ramp_plan(2.0, 0.25, 7, FPS)
check("ramp: 7 steps", steps == 7 and len(factors) == 7)
check("ramp: middle is the slowest and close to the target", min(factors) == factors[3] and factors[3] < 0.26)
check("ramp: symmetric", all(near(factors[i], factors[-1 - i]) for i in range(7)))
check("ramp: ends are nearly normal", factors[0] > 0.9 and factors[-1] > 0.9)
check("ramp: slow-mo makes the section longer", m.ramp_timeline_length(2.0, factors) > 2.0)
_, fast = m.ramp_plan(2.0, 3.0, 5, FPS)
check("ramp: speed-up makes it shorter", m.ramp_timeline_length(2.0, fast) < 2.0 and max(fast) <= 3.0)
check("ramp: steps are lowered for a short ramp", m.ramp_plan(0.5, 0.5, 12, FPS)[0] == 5)
check("ramp: too short", raises(lambda: m.ramp_plan(0.2, 0.5, 6, FPS)))
check("ramp: bad speed", raises(lambda: m.ramp_plan(2.0, 0, 6, FPS)))
check("ramp: bad steps", raises(lambda: m.ramp_plan(2.0, 0.5, 2, FPS)))
bounds = m.ramp_bounds(10.0, 2.0, 4)
check("ramp: bounds", bounds == [10.0, 10.5, 11.0, 11.5, 12.0])

# ---- stagger / words
check("stagger forward", m.stagger_ranks(4, "forward") == [0, 1, 2, 3])
check("stagger reverse", m.stagger_ranks(4, "reverse") == [3, 2, 1, 0])
check("stagger center (even)", m.stagger_ranks(4, "center") == [2, 0, 1, 3])
check("stagger center (odd)", m.stagger_ranks(5, "center") == [3, 1, 0, 2, 4])
check("stagger edges", m.stagger_ranks(5, "edges") == [1, 3, 4, 2, 0])
check("stagger times", m.stagger_times(3, 1.0, 0.1, "forward") == [1.0, 1.1, 1.2000000000000002] or all(near(a, b) for a, b in zip(m.stagger_times(3, 1.0, 0.1, "forward"), [1.0, 1.1, 1.2])))
check("stagger: empty", m.stagger_ranks(0, "forward") == [])
check("stagger: bad order", raises(lambda: m.stagger_ranks(3, "random")))
check("stagger: bad step", raises(lambda: m.stagger_times(3, 0, -1, "forward")))
slots = m.word_slots([0.0, 0.5, 1.0, 1.05], 2.0, FPS)
check("words: slots", [s[0] for s in slots] == [0, 1, 3] and near(slots[0][2], 0.5) and near(slots[2][2], 0.95))
check("words: last slot runs to end", near(slots[-1][1] + slots[-1][2], 2.0))
check("words: unsorted", raises(lambda: m.word_slots([1.0, 0.5], 2.0, FPS)))
check("words: end before last", raises(lambda: m.word_slots([0.0, 1.0], 1.0, FPS)))
check("words: empty", raises(lambda: m.word_slots([], 1.0, FPS)))

# ---- golden numbers for the C# self-test
if "--golden" in sys.argv:
    r = m.Rng(1, 0)
    print("rng(1,0) first three:", [r.next() for _ in range(3)])
    g = m.shake_plan([10.0, -5.0, 0.0], [0.0, 0.0, 3.0], 1.0, 0.2, 1.5, 0.8, 1, 0, 30.0, 10.0, None)
    print("shake times:", g.runs[0].times)
    print("shake pos x:", [round(v[0], 12) for v in g.runs[0].values])
    print("shake pos y:", [round(v[1], 12) for v in g.runs[0].values])
    print("shake rot z:", [round(v[2], 12) for v in g.runs[1].values])
    print("ramp factors:", m.ramp_plan(2.0, 0.25, 7, 30.0)[1])
    print("ramp length:", m.ramp_timeline_length(2.0, m.ramp_plan(2.0, 0.25, 7, 30.0)[1]))

print("motion_ref: all passed" if fails == 0 else f"motion_ref: {fails} FAILED")
sys.exit(1 if fails else 0)
