import json
import os
import struct
import subprocess
import sys
import tempfile
import time


def configure_storage_env() -> None:
    hf_home = os.environ.get("SPARKY_VOICE_ISOLATOR_HF_HOME", "").strip()
    if hf_home:
        os.environ["HF_HOME"] = hf_home
    os.environ.setdefault("HF_HUB_DISABLE_SYMLINKS_WARNING", "1")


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


def load_audio_with_fallback(audio_path: str, ffmpeg_path: str | None, voice_isolation):
    try:
        return voice_isolation.load_audio(audio_path)
    except Exception as orig_exc:
        ffmpeg_exe = (ffmpeg_path or "").strip() or "ffmpeg"
        tmp_fd, tmp_wav = tempfile.mkstemp(prefix="viso_", suffix=".wav")
        os.close(tmp_fd)
        try:
            proc = subprocess.run(
                [ffmpeg_exe, "-y", "-i", audio_path, "-vn", "-acodec", "pcm_f32le", tmp_wav],
                stdout=subprocess.PIPE,
                stderr=subprocess.PIPE,
                check=False,
            )
            if proc.returncode != 0 or not os.path.isfile(tmp_wav) or os.path.getsize(tmp_wav) <= 44:
                err_tail = proc.stderr.decode("utf-8", errors="replace").strip().splitlines()
                detail = err_tail[-1] if err_tail else str(orig_exc)
                raise RuntimeError(f"Could not decode audio '{audio_path}': {detail}") from orig_exc
            return voice_isolation.load_audio(tmp_wav)
        finally:
            if os.path.exists(tmp_wav):
                try:
                    os.unlink(tmp_wav)
                except OSError:
                    pass


def main() -> None:
    repo_dir = os.path.abspath(sys.argv[1]) if len(sys.argv) >= 2 else None

    # Duplicate fd 1 for binary responses and route Python stdout -> stderr so library logs never corrupt the pipe.
    proto_out = os.fdopen(os.dup(1), "wb", buffering=0)
    os.dup2(2, 1)
    sys.stdout = sys.stderr
    proto_in = sys.stdin.buffer

    if sys.platform == "win32":
        import msvcrt
        msvcrt.setmode(sys.stdin.fileno(), os.O_BINARY)
        msvcrt.setmode(proto_out.fileno(), os.O_BINARY)

    configure_storage_env()
    if repo_dir:
        src_dir = os.path.join(repo_dir, "src")
        if os.path.isdir(src_dir) and src_dir not in sys.path:
            sys.path.insert(0, src_dir)

    import torch
    from inworld import voice_isolation
    from inworld.voice_isolation import audio as audio_lib

    vi = voice_isolation.VoiceIsolator("inworld/voice-isolator", mode="offline")
    out_sr = 48000

    proto_out.write(b"VISO")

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
            vocals_path = req.get("vocals_path") or ""
            noise_path = req.get("noise_path") or ""
            if not audio_path or not os.path.isfile(audio_path):
                raise FileNotFoundError(f"Audio file not found: {audio_path}")
            if not vocals_path or not noise_path:
                raise ValueError("vocals_path and noise_path are required.")

            start_sec = float(req.get("source_start_sec") or 0.0)
            dur_sec = float(req.get("duration_sec") or 0.0)
            chunk_seconds = float(req.get("chunk_seconds") or 8.0)
            overlap_seconds = float(req.get("overlap_seconds") or 2.0)
            ffmpeg_path = req.get("ffmpeg_path")

            wav, sr = load_audio_with_fallback(audio_path, ffmpeg_path, voice_isolation)
            if start_sec > 0.0:
                s0 = min(len(wav), max(0, int(round(start_sec * sr))))
                wav = wav[s0:]
            if dur_sec > 0.0:
                s1 = min(len(wav), max(0, int(round(dur_sec * sr))))
                wav = wav[:s1]

            if wav.numel() == 0 or sr <= 0:
                raise ValueError("Selected audio range is empty.")

            use_cuda = vi.device.type == "cuda" and torch.cuda.is_available()
            if use_cuda:
                torch.cuda.synchronize(vi.device)
                torch.cuda.reset_peak_memory_stats(vi.device)

            t0 = time.perf_counter()
            voice = vi.isolate(
                wav,
                sr,
                output_sample_rate=out_sr,
                chunk_seconds=chunk_seconds,
                overlap_seconds=overlap_seconds,
            )
            if use_cuda:
                torch.cuda.synchronize(vi.device)
                peak_vram_mb = torch.cuda.max_memory_allocated(vi.device) / (1024.0 * 1024.0)
            else:
                peak_vram_mb = 0.0
            elapsed = time.perf_counter() - t0

            aligned = audio_lib.resample(wav, sr, out_sr)
            aligned = audio_lib.fit_length(aligned, voice.shape[-1])
            noise = aligned - voice

            if not torch.isfinite(voice).all() or not torch.isfinite(noise).all():
                raise RuntimeError("Model produced non-finite audio samples.")

            # Joint peak-safe scaling preserves exact relative vocals/noise balance without PCM_16 clipping.
            peak = max(float(voice.abs().max()), float(noise.abs().max())) if voice.numel() else 0.0
            if peak > 1.0:
                scale = 1.0 / peak
                voice = voice * scale
                noise = noise * scale

            for out_path in (vocals_path, noise_path):
                parent = os.path.dirname(os.path.abspath(out_path))
                if parent:
                    os.makedirs(parent, exist_ok=True)

            voice_isolation.save_audio(vocals_path, voice, out_sr, subtype="PCM_16")
            voice_isolation.save_audio(noise_path, noise, out_sr, subtype="PCM_16")

            write_response(
                proto_out,
                True,
                {
                    "ok": True,
                    "vocals_path": vocals_path,
                    "noise_path": noise_path,
                    "duration_sec": round(voice.shape[-1] / float(out_sr), 3),
                    "sample_rate": out_sr,
                    "elapsed_sec": round(elapsed, 3),
                    "peak_vram_mb": round(peak_vram_mb, 1),
                },
            )
        except Exception as exc:
            write_response(proto_out, False, {"ok": False, "error": str(exc)})


if __name__ == "__main__":
    main()
