"""Reference implementation of the Stage 3 analysis. The C# BeatAnalysis.cs mirrors this step by step."""
import numpy as np

HOP_SEC = 0.010
LATENCY = 0.69   # fraction of the window: where a flux peak sits relative to the window start (measured with synthetic kicks)


def fft_size(sr):
    return 1024 if sr <= 24000 else 2048


def hann(n):
    return 0.5 - 0.5 * np.cos(2 * np.pi * np.arange(n) / n)


def onset_envelope(x, sr):
    FFT = fft_size(sr)
    hop = max(1, int(round(sr * HOP_SEC)))
    win = hann(FFT)
    n_frames = max(0, (len(x) - FFT) // hop + 1)
    kmax = min(FFT // 2, int(8000 * FFT / sr))
    prev = None
    env = np.zeros(n_frames)
    for i in range(n_frames):
        seg = x[i * hop:i * hop + FFT] * win
        mag = np.abs(np.fft.rfft(seg))[:kmax]
        cur = np.log1p(100.0 * mag / FFT * 4)
        if prev is not None:
            d = cur - prev
            env[i] = d[d > 0].sum()
        prev = cur
    return env, sr / hop, hop


def frame_time(i, sr):
    hop = max(1, int(round(sr * HOP_SEC)))
    return (i * hop + LATENCY * fft_size(sr)) / sr


def moving_mean(v, w):
    # centred moving average, window shrinks at the edges (same as the C# cumulative-sum version)
    n = len(v)
    c = np.concatenate([[0.0], np.cumsum(v)])
    h = w // 2
    out = np.empty(n)
    for i in range(n):
        a, b = max(0, i - h), min(n, i + h + 1)
        out[i] = (c[b] - c[a]) / (b - a)
    return out


def normalise(env, rate):
    mean = moving_mean(env, max(3, int(rate * 0.5)))
    e = np.maximum(env - mean, 0)
    s = e.std()
    return e / s if s > 1e-9 else e


def tempo(env, rate, lo=55.0, hi=200.0):
    n = len(env)
    e = env - env.mean()
    # autocorrelation by FFT
    f = np.fft.rfft(e, 2 * n)
    ac = np.fft.irfft(f * np.conj(f))[:n]
    if ac[0] <= 0:
        return None, 0.0
    ac = ac / ac[0]
    lags = np.arange(int(rate * 60 / hi), min(n - 1, int(rate * 60 / lo)) + 1)
    if len(lags) < 3:
        return None, 0.0
    bpm = 60.0 * rate / lags
    prior = np.exp(-0.5 * (np.log2(bpm / 125.0) / 1.5) ** 2)
    # also credit the double / half lag so the true beat beats its sub-multiples
    score = np.zeros(len(lags))
    for i, l in enumerate(lags):
        s = ac[l]
        if 2 * l < n:
            s += 0.5 * ac[2 * l]
        score[i] = s * prior[i]
    i = int(np.argmax(score))
    l = float(lags[i])
    if 0 < i < len(lags) - 1:
        a, b, c = ac[lags[i - 1]], ac[lags[i]], ac[lags[i + 1]]
        den = a - 2 * b + c
        if abs(den) > 1e-12:
            l += 0.5 * (a - c) / den
    conf = float(max(0.0, min(1.0, (ac[lags[i]] - 0.15) / 0.35)))
    return 60.0 * rate / l, conf


def track_beats(env, rate, bpm, tight=100.0):
    n = len(env)
    period = 60.0 * rate / bpm
    score = env.copy()
    back = -np.ones(n, dtype=int)
    lo, hi = int(round(period * 0.5)), int(round(period * 2.0))
    for t in range(n):
        best, arg = 0.0, -1
        for p in range(max(0, t - hi), t - lo + 1):
            if p < 0:
                continue
            pen = -tight * np.log((t - p) / period) ** 2
            v = score[p] + pen
            if arg < 0 or v > best:
                best, arg = v, p
        if arg >= 0 and best > 0:
            score[t] = env[t] + best
            back[t] = arg
        # else: starts a new chain
    # best end in the last period
    tail = max(0, n - int(period))
    end = tail + int(np.argmax(score[tail:]))
    beats = []
    t = end
    while t >= 0:
        beats.append(t)
        t = back[t]
    beats.reverse()
    return beats


def refine_beats(beats, env):
    # snap each beat to the local env maximum within +-2 frames
    out = []
    for b in beats:
        a, z = max(0, b - 2), min(len(env), b + 3)
        out.append(a + int(np.argmax(env[a:z])))
    return out


def downbeat_phase(strengths, bpb=4):
    """Which of the `bpb` beat positions carries the most onset energy: the index (0..bpb-1) of the first bar start."""
    if len(strengths) < 2 * bpb:
        return 0
    sums = [sum(strengths[p::bpb]) / len(strengths[p::bpb]) for p in range(bpb)]
    return int(np.argmax(sums))


def onsets(env, rate, min_gap=0.05):
    mean = moving_mean(env, max(3, int(rate * 0.3)))
    thr = mean + 0.5
    res = []
    last = -1e9
    for i in range(1, len(env) - 1):
        if env[i] >= env[i - 1] and env[i] > env[i + 1] and env[i] > thr[i] and (i - last) / rate >= min_gap:
            res.append((i / rate, float(env[i])))
            last = i
    return res


def energy(x, sr, step=0.5):
    n = int(sr * step)
    cnt = len(x) // n
    rms = np.array([np.sqrt(np.mean(x[i * n:(i + 1) * n] ** 2)) for i in range(cnt)]) if cnt else np.zeros(0)
    db = 20 * np.log10(np.maximum(rms, 1e-6))
    return db


def sections(x, sr, env, rate, win=4, min_gap=8, thr=1.0):
    """Section changes: per 1 s block loudness (dB), onset activity and brightness (zero crossings); novelty is the distance
    between the mean of the `win` blocks before and after each second, in fixed units (4 dB, 1.7x activity, 1.5x brightness)."""
    blk = int(sr)
    cnt = len(x) // blk
    if cnt < 2 * win + 2:
        return []
    feat = np.zeros((cnt, 3))
    for i in range(cnt):
        s = x[i * blk:(i + 1) * blk]
        db = 20 * np.log10(max(1e-6, np.sqrt(np.mean(s ** 2))))
        feat[i, 0] = max(db, -70.0) / 4.0
        zc = np.mean(np.abs(np.diff(np.signbit(s).astype(np.int8)))) * 100
        feat[i, 1] = np.log2(zc + 0.2) / 0.6
        a, b = int(i * rate), min(len(env), int((i + 1) * rate))
        act = env[a:b].mean() if b > a else 0.0
        feat[i, 2] = np.log2(act + 0.05) / 0.8
    nov = np.zeros(cnt)
    for i in range(win, cnt - win + 1):
        nov[i] = np.linalg.norm(feat[i:i + win].mean(axis=0) - feat[i - win:i].mean(axis=0))
    peaks = [i for i in range(1, cnt - 1) if nov[i] >= nov[i - 1] and nov[i] > nov[i + 1] and nov[i] > thr]
    peaks.sort(key=lambda i: -nov[i])
    chosen = []
    for p in peaks:
        if all(abs(p - c) >= min_gap for c in chosen):
            chosen.append(p)
    chosen.sort()
    out = []
    for p in chosen:
        d = (feat[p:p + win, 0].mean() - feat[p - win:p, 0].mean()) * 4.0   # back to dB
        out.append((float(p), 'up' if d > 2.0 else 'down' if d < -2.0 else 'change', float(nov[p])))
    return out


def analyse(x, sr, lo=55.0, hi=200.0):
    env_raw, rate, hop = onset_envelope(x, sr)
    empty = dict(bpm=None, conf=0.0, beats=[], onsets=[], env=np.zeros(0), rate=rate, sections=[], energy=energy(x, sr))
    if len(env_raw) < int(rate * 3):
        return empty
    env = normalise(env_raw, rate)
    bpm, conf = tempo(env, rate, lo, hi)
    peaky = float(env_raw.max() / max(1e-9, env_raw.mean()))
    conf *= max(0.0, min(1.0, (peaky - 1.8) / 2.0))     # noise and sustained tones have no peaks to count
    beats = []
    strengths, phase = [], 0
    if bpm:
        b = refine_beats(track_beats(env, rate, bpm), env)
        beats = [frame_time(i, sr) for i in b]
        strengths = [float(env[i]) for i in b]
        phase = downbeat_phase(strengths, 4)
    ons = [(frame_time(int(round(t * rate)), sr), v) for t, v in onsets(env, rate)]
    alts = [round(v, 1) for v in ((bpm / 2, bpm * 2) if bpm else ()) if lo * 0.9 <= v <= hi * 1.1]
    return dict(bpm=bpm, alts=alts, conf=conf, beats=beats, phase=phase, onsets=ons, env=env, rate=rate,
                sections=sections(x, sr, env, rate), energy=energy(x, sr))
