import json
import os
import struct
import sys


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
    repo_dir = os.path.abspath(sys.argv[1])

    # Binary responses go to a copy of stdout; model logs go to stderr so they never corrupt the pipe.
    proto_out = os.fdopen(os.dup(1), "wb", buffering=0)
    os.dup2(2, 1)
    sys.stdout = sys.stderr
    proto_in = sys.stdin.buffer

    if sys.platform == "win32":
        import msvcrt
        msvcrt.setmode(sys.stdin.fileno(), os.O_BINARY)
        msvcrt.setmode(proto_out.fileno(), os.O_BINARY)

    import numpy as np
    import soundfile as sf
    import soxr
    from crisperwhisper import CrisperWhisperModel

    model = CrisperWhisperModel(os.path.join(repo_dir, "checkpoints", "CrisperWhisper2.0_large"), backend="transformers")
    codes = {"english": "en", "chinese": "zh", "japanese": "ja", "spanish": "es", "french": "fr", "german": "de", "korean": "ko", "russian": "ru"}

    def run_asr(wav: np.ndarray, sr: int, language: str) -> dict:
        print("SPARKY_STAGE:transcribing", flush=True)
        res = model.transcribe(wav, language=language, word_timestamps=True)
        print("SPARKY_STAGE:gaps", flush=True)
        words = [{"word": w.word.strip(), "start_sec": round(float(w.start), 3), "end_sec": round(float(w.end), 3)} for w in res.words]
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
        return {"speaker": 1, "language": language, "text": res.text.strip(), "words": words, "gaps": gaps}

    proto_out.write(b"CRSP")

    while True:
        hdr = proto_in.read(4)
        if not hdr:
            break
        if len(hdr) < 4:
            hdr += read_exact(proto_in, 4 - len(hdr))
        req = json.loads(read_exact(proto_in, struct.unpack("<I", hdr)[0]).decode("utf-8"))
        try:
            wav, sr = sf.read(req["audio_path"], dtype="float32", always_2d=True)
            wav = wav.mean(axis=1)
            start = int(float(req.get("source_start_sec") or 0.0) * sr)
            length = int(float(req.get("duration_sec") or 0.0) * sr)
            wav = wav[start : start + length] if length > 0 else wav[start:]
            if wav.size == 0:
                raise ValueError("Selected audio range is empty.")
            if sr != 16000:
                wav = soxr.resample(wav, sr, 16000)
            wav = np.ascontiguousarray(wav, dtype=np.float32)
            lang = (req.get("language") or "").strip().lower()
            entry = run_asr(wav, 16000, codes.get(lang, "en"))
            write_response(proto_out, True, {"ok": True, "duration_sec": round(len(wav) / 16000, 3), "speakers": [entry]})
        except Exception as exc:
            write_response(proto_out, False, {"error": str(exc)})


if __name__ == "__main__":
    main()
