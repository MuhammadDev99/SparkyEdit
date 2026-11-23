import sys
import numpy as np
sys.path.insert(0, __import__('os').path.dirname(__import__('os').path.abspath(__file__)))
import beats_ref as B

SR = 22050


def kick(sr, amp=1.0):
    t = np.arange(int(sr * 0.15)) / sr
    return amp * np.sin(2 * np.pi * (140 * np.exp(-t * 25) + 40) * t) * np.exp(-t * 22)


def hat(sr, rng, amp=0.3):
    t = np.arange(int(sr * 0.04)) / sr
    return amp * rng.standard_normal(len(t)) * np.exp(-t * 120)


def track(bpm, dur, offset, sr=SR, loud_after=None, seed=1, hats=False, noise=0.01):
    rng = np.random.default_rng(seed)
    x = noise * rng.standard_normal(int(dur * sr))
    period = 60.0 / bpm
    t = offset
    truth = []
    while t < dur - 0.2:
        amp = 1.0 if (loud_after is None or t >= loud_after) else 0.25
        k = kick(sr, amp)
        i = int(t * sr)
        x[i:i + len(k)] += k[:len(x) - i]
        truth.append(t)
        if hats and (loud_after is None or t >= loud_after):
            h = hat(sr, rng)
            j = int((t + period / 2) * sr)
            if j + len(h) < len(x):
                x[j:j + len(h)] += h
        t += period
    return x, np.array(truth)


def check(name, ok, extra=''):
    print(('  ok   ' if ok else '  FAIL ') + name + ' ' + extra)
    return ok


fails = 0
for bpm, off in [(120, 0.23), (90, 0.5), (140, 0.1), (75, 0.0), (174, 0.31), (60, 0.4), (100, 0.0)]:
    x, truth = track(bpm, 30, off)
    r = B.analyse(x, SR)
    ok1 = r['bpm'] is not None and (abs(r['bpm'] - bpm) / bpm < 0.01 or (bpm == 174 and abs(r['bpm'] - 87) < 1.5 and any(abs(a - 174) < 2 for a in r['alts'])))
    fails += not check(f'{bpm} bpm detected', ok1, f"got {r['bpm']}")
    b = np.array(r['beats'])
    if bpm == 174:
        r = B.analyse(x, SR, lo=120)
        fails += not check('174 bpm with tempo range 120-200', abs(r['bpm'] - 174) < 2, f"got {r['bpm']}")
        b = np.array(r['beats'])
    # every true beat should have a detected beat within 40 ms
    if len(b):
        errs = [np.min(np.abs(b - t)) for t in truth]
        ok2 = np.percentile(errs, 95) < 0.04 and len(b) >= len(truth) - 2
        fails += not check(f'{bpm} bpm beats within 40ms', ok2, f"p95 {np.percentile(errs,95)*1000:.0f}ms, {len(b)} vs {len(truth)}")
    else:
        fails += not check(f'{bpm} bpm beats', False, 'none')

# with hats on off-beats (harder for octave)
x, truth = track(128, 30, 0.2, hats=True)
r = B.analyse(x, SR)
fails += not check('128 bpm with offbeat hats', r['bpm'] and abs(r['bpm'] - 128) < 1.5, f"got {r['bpm']}")

# accented downbeat: every 4th kick louder, first accent at beat index 2
def accented(bpm, dur, first_acc):
    x, truth = track(bpm, dur, 0.2)
    for k, tt in enumerate(truth):
        if (k - first_acc) % 4 == 0:
            kk = kick(SR, 0.9); i = int(tt * SR); x[i:i + len(kk)] += kk[:len(x) - i]
    return x, truth
for fa in (0, 2):
    x, truth = accented(120, 30, fa)
    r = B.analyse(x, SR)
    bt = np.array(r['beats']); first = int(np.argmin(np.abs(truth[fa] - bt)))
    fails += not check(f'downbeat phase for accent at beat {fa}', (first - r['phase']) % 4 == 0, f"phase {r['phase']} accent idx {first}")

# energy step at 15 s: sections
x, truth = track(120, 40, 0.0, loud_after=20, hats=True)
r = B.analyse(x, SR)
secs = r['sections']
fails += not check('section found near 20 s', any(abs(s[0] - 20) <= 2.5 for s in secs), str(secs))
fails += not check('section is "up"', any(abs(s[0] - 20) <= 2.5 and s[1] == 'up' for s in secs))
fails += not check('no spurious sections in steady track', len(B.analyse(*track(120, 40, 0.0)[:1], SR)['sections']) == 0,
                   str(B.analyse(*track(120, 40, 0.0)[:1], SR)['sections']))

# silence
r = B.analyse(np.zeros(SR * 10), SR)
fails += not check('silence: no tempo, no beats', r['bpm'] is None or len(r['beats']) == 0, f"{r['bpm']}")
# short
r = B.analyse(np.zeros(SR // 2), SR)
fails += not check('very short audio does not crash', True)
# noise
rng = np.random.default_rng(3)
r = B.analyse(0.1 * rng.standard_normal(SR * 15), SR)
fails += not check('noise: low confidence', r['conf'] < 0.3, f"conf {r['conf']:.2f}")
t_ = np.arange(SR * 20) / SR
r = B.analyse(0.3 * np.sin(2 * np.pi * 220 * t_) + 0.2 * np.sin(2 * np.pi * 330 * t_), SR)
fails += not check('sustained pad: low confidence', r['conf'] < 0.3, f"conf {r['conf']:.2f}")
for bpm in (120,):
    x, _ = track(bpm, 20, 0.23, sr=44100)
    r = B.analyse(x, 44100)
    b = np.array(r['beats']); e = [np.min(np.abs(b - t)) for t in _]
    fails += not check('44.1 kHz timing', np.percentile(e, 95) < 0.02, f'p95 {np.percentile(e,95)*1000:.0f}ms')
print('FAILED' if fails else 'all passed', fails)
