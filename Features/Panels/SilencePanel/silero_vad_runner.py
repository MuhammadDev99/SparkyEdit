#!/usr/bin/env python3
"""Run Silero VAD + 1ms waveform RMS tail refinement on a WAV slice.

Prints a single JSON line to stdout:
  {"ok": true, "islands": [[start_sec, end_sec], ...], "elapsed": 0.42}
Times are relative to --start.
"""
import argparse
import json
import sys
import time
import wave

import numpy as np


def read_wav_slice(wav_path: str, start_sec: float, duration_sec: float):
    with wave.open(wav_path, "rb") as wf:
        sr = wf.getframerate()
        ch = wf.getnchannels()
        sw = wf.getsampwidth()
        total = wf.getnframes()

        s_frame = max(0, min(total, int(round(start_sec * sr))))
        if duration_sec > 0:
            e_frame = max(s_frame, min(total, s_frame + int(round(duration_sec * sr))))
        else:
            e_frame = total

        n = e_frame - s_frame
        if n <= 0:
            return sr, np.zeros(0, dtype=np.float32)

        wf.setpos(s_frame)
        raw = wf.readframes(n)

    if sw == 2:
        data = np.frombuffer(raw, dtype=np.int16).astype(np.float32) / 32768.0
    elif sw == 4:
        # Assume int32 PCM (standard for SparkyEdit conformed WAVs)
        data = np.frombuffer(raw, dtype=np.int32).astype(np.float32) / 2147483648.0
    elif sw == 3:
        b = np.frombuffer(raw, dtype=np.uint8).reshape(-1, 3)
        v = b[:, 0].astype(np.int32) | (b[:, 1].astype(np.int32) << 8) | (b[:, 2].astype(np.int32) << 16)
        v = np.where(v >= 0x800000, v - 0x1000000, v)
        data = v.astype(np.float32) / 8388608.0
    elif sw == 1:
        data = (np.frombuffer(raw, dtype=np.uint8).astype(np.float32) - 128.0) / 128.0
    else:
        raise ValueError(f"Unsupported WAV sample width: {sw} bytes")

    if ch > 1:
        data = data.reshape(-1, ch).mean(axis=1)
    return sr, data


def to_16k(mono: np.ndarray, sr: int) -> np.ndarray:
    if sr == 16000:
        return mono.astype(np.float32, copy=False)
    if sr == 48000:
        trim = (len(mono) // 3) * 3
        if trim == 0:
            return np.zeros(0, dtype=np.float32)
        return mono[:trim].reshape(-1, 3).mean(axis=1).astype(np.float32)
    target_n = int(round(len(mono) * 16000.0 / sr))
    if target_n <= 0:
        return np.zeros(0, dtype=np.float32)
    x_old = np.linspace(0.0, 1.0, len(mono), endpoint=False)
    x_new = np.linspace(0.0, 1.0, target_n, endpoint=False)
    return np.interp(x_new, x_old, mono).astype(np.float32)


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--wav", required=True)
    ap.add_argument("--start", type=float, default=0.0)
    ap.add_argument("--duration", type=float, default=0.0)
    ap.add_argument("--threshold", type=float, default=0.5)
    ap.add_argument("--min-silence-ms", type=int, default=150)
    args = ap.parse_args()

    t0 = time.time()
    try:
        import torch
        from silero_vad import get_speech_timestamps, load_silero_vad

        sr, mono = read_wav_slice(args.wav, args.start, args.duration)
        if len(mono) == 0:
            print(json.dumps({"ok": True, "islands": [], "elapsed": round(time.time() - t0, 3)}))
            return

        audio_dur = len(mono) / sr
        audio_16k = to_16k(mono, sr)
        model = load_silero_vad()
        ts = get_speech_timestamps(
            torch.from_numpy(audio_16k),
            model,
            sampling_rate=16000,
            threshold=args.threshold,
            min_silence_duration_ms=args.min_silence_ms,
            min_speech_duration_ms=80,
            speech_pad_ms=0,
            return_seconds=True,
        )
        vad_islands = [[float(seg["start"]), float(seg["end"])] for seg in ts]

        if not vad_islands:
            print(json.dumps({"ok": True, "islands": [], "elapsed": round(time.time() - t0, 3)}))
            return

        # 1ms-hop, 5ms-window RMS envelope on original-rate mono signal
        hop_1ms = max(1, int(round(sr / 1000.0)))
        n_ms = len(mono) // hop_1ms
        if n_ms < 10:
            print(json.dumps({"ok": True, "islands": vad_islands, "elapsed": round(time.time() - t0, 3)}))
            return

        blocks = mono[: n_ms * hop_1ms].reshape(n_ms, hop_1ms)
        sq_1ms = np.mean(blocks * blocks, axis=1)
        kernel = np.ones(5, dtype=np.float32) / 5.0
        rms_1ms = np.sqrt(np.convolve(sq_1ms, kernel, mode="same"))
        p10 = float(np.percentile(rms_1ms, 10))
        silence_thr = max(p10 * 2.5, 0.004)

        refined = []
        for idx, (s, e) in enumerate(vad_islands):
            left_bound = 0.0 if idx == 0 else (vad_islands[idx - 1][1] + s) * 0.5
            right_bound = audio_dur if idx == len(vad_islands) - 1 else (e + vad_islands[idx + 1][0]) * 0.5

            # Walk end forward 1ms at a time up to +0.25s until 30ms consecutive <= silence_thr
            i_e0 = int(np.clip(round(e * 1000), 0, n_ms - 1))
            i_e1 = int(np.clip(round(min(e + 0.25, right_bound) * 1000), i_e0, n_ms - 1))
            new_e_ms = i_e0
            quiet_run = 0
            found_quiet = False
            for i in range(i_e0, i_e1 + 1):
                if rms_1ms[i] <= silence_thr:
                    quiet_run += 1
                    if quiet_run >= 30:
                        new_e_ms = i - 29
                        found_quiet = True
                        break
                else:
                    quiet_run = 0
            if not found_quiet and i_e1 > i_e0:
                new_e_ms = i_e0 + int(np.argmin(rms_1ms[i_e0 : i_e1 + 1]))
            new_e = min(right_bound, new_e_ms / 1000.0 + 0.025)

            # Walk start backward 1ms at a time up to -0.20s until 30ms consecutive <= silence_thr
            i_s1 = int(np.clip(round(s * 1000), 0, n_ms - 1))
            i_s0 = int(np.clip(round(max(s - 0.20, left_bound) * 1000), 0, i_s1))
            new_s_ms = i_s1
            quiet_run = 0
            found_quiet = False
            for i in range(i_s1, i_s0 - 1, -1):
                if rms_1ms[i] <= silence_thr:
                    quiet_run += 1
                    if quiet_run >= 30:
                        new_s_ms = i + 29
                        found_quiet = True
                        break
                else:
                    quiet_run = 0
            if not found_quiet and i_s1 > i_s0:
                new_s_ms = i_s0 + int(np.argmin(rms_1ms[i_s0 : i_s1 + 1]))
            new_s = max(left_bound, new_s_ms / 1000.0 - 0.025)

            refined.append([round(max(0.0, new_s), 3), round(min(audio_dur, new_e), 3)])

        # Merge islands whose refined gap is < 0.12s
        islands = []
        for s, e in refined:
            if e <= s:
                continue
            if islands and (s - islands[-1][1]) < 0.12:
                islands[-1][1] = max(islands[-1][1], e)
            else:
                islands.append([s, e])

        print(json.dumps({
            "ok": True,
            "islands": islands,
            "silence_thr": round(silence_thr, 5),
            "elapsed": round(time.time() - t0, 3),
        }))
    except Exception as ex:
        print(json.dumps({"ok": False, "error": str(ex)}))
        sys.exit(1)


if __name__ == "__main__":
    main()
