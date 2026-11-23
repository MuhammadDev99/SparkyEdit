import json
import os
import struct
import sys
import wave


def configure_storage_env() -> None:
    storage_dir = r"D:\TTS_Storage"
    if not os.environ.get("HF_HOME") and os.path.isdir(storage_dir):
        os.environ.setdefault("HF_HOME", os.path.join(storage_dir, "hf_cache"))
        os.environ.setdefault("HF_HUB_CACHE", os.path.join(storage_dir, "checkpoints", "hf_cache"))
        os.environ.setdefault("MODELSCOPE_CACHE", os.path.join(storage_dir, "ms_cache"))
        os.environ.setdefault("TMP", os.path.join(storage_dir, "tmp"))
        os.environ.setdefault("TEMP", os.path.join(storage_dir, "tmp"))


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


def wav_info(path: str) -> tuple[float, int, int]:
    with wave.open(path, "rb") as wf:
        frames = wf.getnframes()
        rate = wf.getframerate()
        channels = wf.getnchannels()
        dur = frames / float(rate) if rate else 0.0
    return dur, rate, channels


def main() -> None:
    if len(sys.argv) < 2:
        sys.stderr.write("tts_worker: missing repo_dir argument\n")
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
    if repo_dir not in sys.path:
        sys.path.insert(0, repo_dir)

    import torch
    from indextts.infer_v2_5 import IndexTTS2

    use_bf16 = bool(torch.cuda.is_available() and torch.cuda.is_bf16_supported())
    tts = IndexTTS2(
        cfg_path=os.path.join(repo_dir, "checkpoints", "config.yaml"),
        model_dir=os.path.join(repo_dir, "checkpoints"),
        use_bf16=use_bf16,
        use_cuda_kernel=False,
        use_deepspeed=False,
        use_qwen_emo=True,
    )

    proto_out.write(b"ITTS")

    while True:
        hdr = proto_in.read(4)
        if not hdr:
            break
        if len(hdr) < 4:
            hdr += read_exact(proto_in, 4 - len(hdr))
        length = struct.unpack("<I", hdr)[0]
        req = json.loads(read_exact(proto_in, length).decode("utf-8"))

        try:
            text = (req.get("text") or "").strip()
            voice_path = req.get("voice_path") or ""
            output_path = req.get("output_path") or ""
            lang = req.get("lang") or "EN"
            duration_factor = float(req.get("duration_factor") or 1.0)
            emo_mode = req.get("emo_mode") or "voice"
            emo_alpha = float(req.get("emo_alpha") if req.get("emo_alpha") is not None else 0.7)

            if not text:
                raise ValueError("Script text is empty.")
            if not voice_path or not os.path.isfile(voice_path):
                raise FileNotFoundError(f"Voice reference not found: {voice_path}")
            if not output_path:
                raise ValueError("Missing output_path.")

            os.makedirs(os.path.dirname(os.path.abspath(output_path)), exist_ok=True)

            infer_kwargs = {
                "spk_audio_prompt": voice_path,
                "text": text,
                "output_path": output_path,
                "lang": lang,
                "duration_factor": max(0.4, min(2.2, duration_factor)),
                "use_random": False,
                "verbose": False,
            }

            if emo_mode == "sliders":
                raw_vec = req.get("emo_vector") or [0.0] * 8
                vec = [float(x) for x in raw_vec[:8]]
                if len(vec) < 8:
                    vec.extend([0.0] * (8 - len(vec)))
                if any(v > 1e-4 for v in vec):
                    infer_kwargs["emo_vector"] = tts.normalize_emo_vec(vec, apply_bias=True)
            elif emo_mode == "text":
                emo_text = (req.get("emo_text") or "").strip()
                if emo_text:
                    infer_kwargs["use_emo_text"] = True
                    infer_kwargs["emo_text"] = emo_text
                    infer_kwargs["emo_alpha"] = max(0.0, min(1.0, emo_alpha))
            elif emo_mode == "audio":
                emo_audio = req.get("emo_audio_path") or ""
                if emo_audio and os.path.isfile(emo_audio):
                    infer_kwargs["emo_audio_prompt"] = emo_audio
                    infer_kwargs["emo_alpha"] = max(0.0, min(1.0, emo_alpha))

            tts.infer(**infer_kwargs)
            dur, sr, ch = wav_info(output_path)
            write_response(
                proto_out,
                True,
                {
                    "ok": True,
                    "output_path": output_path,
                    "duration_sec": round(dur, 4),
                    "sample_rate": sr,
                    "channels": ch,
                },
            )
        except Exception as exc:
            write_response(proto_out, False, {"error": str(exc)})


if __name__ == "__main__":
    main()
