import json
import os
import struct
import sys


def configure_storage_env() -> None:
    if not os.environ.get("HF_HOME"):
        if os.path.isdir(r"D:\TTS_Storage"):
            os.environ.setdefault("HF_HOME", r"D:\TTS_Storage\hf_cache")
            os.environ.setdefault("TMP", r"D:\TTS_Storage\tmp")
            os.environ.setdefault("TEMP", r"D:\TTS_Storage\tmp")
        if os.path.isdir(r"D:\STT_Storage\checkpoints\hf_cache"):
            os.environ.setdefault("HF_HUB_CACHE", r"D:\STT_Storage\checkpoints\hf_cache")


def read_exact(stream, n: int) -> bytes:
    buf = bytearray()
    while len(buf) < n:
        chunk = stream.read(n - len(buf))
        if not chunk:
            raise EOFError("stdin closed")
        buf.extend(chunk)
    return bytes(buf)


def write_response(stream, ok: bool, payload: dict) -> None:
    raw = json.dumps(payload, ensure_ascii=False).encode("utf-8")
    stream.write(b"\x01" if ok else b"\x00")
    stream.write(struct.pack("<I", len(raw)))
    stream.write(raw)


def main() -> None:
    if len(sys.argv) < 2:
        sys.stderr.write("transcribe_worker: missing repo_dir argument\n")
        sys.exit(2)

    repo_dir = os.path.abspath(sys.argv[1])

    # Duplicate fd 1 for binary responses and route Python stdout -> stderr so model logs never corrupt the pipe.
    proto_out = os.fdopen(os.dup(1), "wb", buffering=0)
    os.dup2(2, 1)
    sys.stdout = sys.stderr
    proto_in = sys.stdin.buffer

    if sys.platform == "win32":
        import msvcrt
        msvcrt.setmode(sys.stdin.fileno(), os.O_BINARY)
        msvcrt.setmode(proto_out.fileno(), os.O_BINARY)

    configure_storage_env()
    os.chdir(repo_dir)

    import librosa
    import numpy as np
    import soundfile as sf
    import torch
    from qwen_asr import Qwen3ASRModel

    if torch.cuda.is_available():
        device_map = "cuda:0"
        model_dtype = torch.bfloat16 if torch.cuda.is_bf16_supported() else torch.float16
    else:
        device_map = "cpu"
        model_dtype = torch.float32

    asr_model = Qwen3ASRModel.from_pretrained(
        "checkpoints/Qwen3-ASR-1.7B",
        dtype=model_dtype,
        device_map=device_map,
        max_inference_batch_size=8,
        max_new_tokens=1024,
        forced_aligner="checkpoints/Qwen3-ForcedAligner-0.6B",
        forced_aligner_kwargs=dict(
            dtype=model_dtype,
            device_map=device_map,
        ),
    )

    separator_model = None

    def get_separator():
        nonlocal separator_model
        if separator_model is None:
            from clearvoice import ClearVoice
            separator_model = ClearVoice(task="speech_separation", model_names=["MossFormer2_SS_16K"])
        return separator_model

    def load_audio_slice(path: str, start_sec: float, dur_sec: float) -> tuple[np.ndarray, int]:
        try:
            wav, sr = sf.read(path, dtype="float32")
            if wav.ndim > 1:
                wav = wav.mean(axis=1)
        except Exception:
            wav, sr = librosa.load(path, sr=None, mono=True)

        wav = np.ascontiguousarray(wav, dtype=np.float32)
        if start_sec > 0.0:
            s0 = min(len(wav), max(0, int(round(start_sec * sr))))
            wav = wav[s0:]
        if dur_sec > 0.0:
            s1 = min(len(wav), max(0, int(round(dur_sec * sr))))
            wav = wav[:s1]
        return np.ascontiguousarray(wav, dtype=np.float32), int(sr)

    def run_asr(wav: np.ndarray, sr: int, lang_arg, speaker_idx: int) -> dict:
        try:
            res = asr_model.transcribe(
                audio=(wav, sr),
                language=lang_arg,
                return_time_stamps=True,
            )[0]
        except Exception as align_exc:
            sys.stderr.write(f"Forced alignment fallback (speaker {speaker_idx}): {align_exc}\n")
            res = asr_model.transcribe(
                audio=(wav, sr),
                language=lang_arg,
                return_time_stamps=False,
            )[0]

        words = []
        if res.time_stamps:
            for item in res.time_stamps:
                words.append(
                    {
                        "word": item.text,
                        "start_sec": round(float(item.start_time), 3),
                        "end_sec": round(float(item.end_time), 3),
                    }
                )
        # Pauses between words, with how much of each is audible: fillers the model left out show up here
        gaps = []
        hop = max(1, int(0.03 * sr))
        frames = len(wav) // hop
        if words and frames:
            rms = np.sqrt(np.mean(wav[: frames * hop].reshape(frames, hop) ** 2, axis=1))
            level = 20 * np.log10(rms + 1e-9)
            threshold = (np.percentile(level, 10) + np.percentile(level, 80)) / 2
            edges = [0.0] + [w["end_sec"] for w in words]
            starts = [w["start_sec"] for w in words] + [len(wav) / sr]
            for a, b in zip(edges, starts):
                if b - a > 0.4:
                    part = level[int(a * sr) // hop : int(b * sr) // hop]
                    sound = float((part > threshold).sum()) * hop / sr
                    gaps.append({"start_sec": round(a, 3), "end_sec": round(b, 3), "sound_sec": round(sound, 2)})
        return {
            "gaps": gaps,
            "speaker": speaker_idx,
            "language": res.language or "",
            "text": (res.text or "").strip(),
            "words": words,
        }

    proto_out.write(b"QASR")

    while True:
        hdr = proto_in.read(4)
        if not hdr:
            break
        if len(hdr) < 4:
            hdr += read_exact(proto_in, 4 - len(hdr))
        length = struct.unpack("<I", hdr)[0]
        req = json.loads(read_exact(proto_in, length).decode("utf-8"))

        try:
            audio_path = req.get("audio_path") or ""
            if not audio_path or not os.path.isfile(audio_path):
                raise FileNotFoundError(f"Audio file not found: {audio_path}")

            start_sec = float(req.get("source_start_sec") or 0.0)
            dur_sec = float(req.get("duration_sec") or 0.0)
            lang_raw = (req.get("language") or "").strip()
            lang_arg = None if (not lang_raw or lang_raw.lower() == "auto") else lang_raw
            separate = bool(req.get("separate_speakers"))

            wav, sr = load_audio_slice(audio_path, start_sec, dur_sec)
            if wav.size == 0 or sr <= 0:
                raise ValueError("Selected audio range is empty.")

            speakers = []
            if separate:
                wav_16k = wav if sr == 16000 else librosa.resample(wav, orig_sr=sr, target_sr=16000)
                wav_16k = np.ascontiguousarray(wav_16k, dtype=np.float32)
                sep = get_separator()
                sep_out = sep(np.expand_dims(wav_16k, axis=0), False)  # shape [2, 1, length]
                stems = [np.ascontiguousarray(sep_out[i, 0, :], dtype=np.float32) for i in range(sep_out.shape[0])]
                peaks = [float(np.max(np.abs(s))) if s.size else 0.0 for s in stems]
                max_peak = max(peaks) if peaks else 0.0
                for idx, (stem, pk) in enumerate(zip(stems, peaks), start=1):
                    # Skip near-silent ghost stems so residual separation noise is not hallucinated into captions.
                    if pk <= 1e-4 or (max_peak > 0.0 and pk < 0.04 * max_peak):
                        continue
                    norm_stem = np.clip(stem * (0.9 / pk), -1.0, 1.0).astype(np.float32)
                    entry = run_asr(norm_stem, 16000, lang_arg, idx)
                    if entry["text"]:
                        speakers.append(entry)
                if not speakers:
                    speakers.append(run_asr(wav, sr, lang_arg, 1))
            else:
                speakers.append(run_asr(wav, sr, lang_arg, 1))

            write_response(
                proto_out,
                True,
                {
                    "ok": True,
                    "duration_sec": round(len(wav) / float(sr), 3),
                    "speakers": speakers,
                },
            )
        except Exception as exc:
            write_response(proto_out, False, {"error": str(exc)})


if __name__ == "__main__":
    main()
