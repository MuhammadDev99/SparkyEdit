import json
import os
import struct
import sys
import time


def configure_env() -> None:
    if not os.environ.get("HF_HOME"):
        hf_home = os.environ.get("SPARKY_HF_HOME") or r"D:\hf_cache"
        if os.path.isdir(hf_home):
            os.environ.setdefault("HF_HOME", hf_home)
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


def main() -> None:
    if len(sys.argv) < 2:
        sys.stderr.write("image_gen_worker: missing work_dir argument\n")
        sys.exit(2)

    work_dir = os.path.abspath(sys.argv[1])

    # Duplicate fd 1 for binary responses and route Python stdout -> stderr so model logs never corrupt the pipe.
    proto_out = os.fdopen(os.dup(1), "wb", buffering=0)
    os.dup2(2, 1)
    sys.stdout = sys.stderr
    proto_in = sys.stdin.buffer

    if sys.platform == "win32":
        import msvcrt
        msvcrt.setmode(sys.stdin.fileno(), os.O_BINARY)
        msvcrt.setmode(proto_out.fileno(), os.O_BINARY)

    configure_env()
    os.chdir(work_dir)

    import torch
    from diffusers import Krea2Pipeline
    from nunchaku.models.transformers.transformer_krea2 import NunchakuKrea2Transformer2DModel

    transformer = NunchakuKrea2Transformer2DModel.from_pretrained(
        "felipesztutman/Krea-2-Turbo-W4A4-Nunchaku/svdq-int4_r32-krea-2-turbo.safetensors",
        torch_dtype=torch.bfloat16,
    )
    pipe = Krea2Pipeline.from_pretrained(
        "krea/Krea-2-Turbo",
        transformer=transformer,
        torch_dtype=torch.bfloat16,
        ignore_patterns=["transformer/*", "turbo.safetensors", "images/*"],
    )
    pipe.transformer.to("cuda")
    pipe.vae.to("cuda")
    pipe.vae.enable_tiling()
    torch.cuda.synchronize()

    proto_out.write(b"KREA")

    while True:
        hdr = proto_in.read(4)
        if not hdr:
            break
        if len(hdr) < 4:
            hdr += read_exact(proto_in, 4 - len(hdr))
        length = struct.unpack("<I", hdr)[0]
        req = json.loads(read_exact(proto_in, length).decode("utf-8"))

        try:
            prompt = (req.get("prompt") or "").strip()
            output_path = req.get("output_path") or ""
            width = int(req.get("width") or 768)
            height = int(req.get("height") or 768)
            steps = max(1, min(20, int(req.get("steps") or 4)))
            req_seed = req.get("seed")
            seed = int(req_seed) if req_seed is not None and int(req_seed) >= 0 else (int(torch.seed()) & 0x7FFF_FFFF_FFFF_FFFF)

            if not prompt:
                raise ValueError("Prompt is empty.")
            if not output_path:
                raise ValueError("Missing output_path.")

            os.makedirs(os.path.dirname(os.path.abspath(output_path)), exist_ok=True)
            generator = torch.Generator(device="cuda").manual_seed(seed)

            t0 = time.perf_counter()
            pipe.text_encoder.to("cuda")
            with torch.no_grad():
                prompt_embeds, prompt_embeds_mask = pipe.encode_prompt(prompt=prompt, device="cuda")
            pipe.text_encoder.to("cpu")
            torch.cuda.empty_cache()

            image = pipe(
                prompt_embeds=prompt_embeds,
                prompt_embeds_mask=prompt_embeds_mask,
                width=width,
                height=height,
                num_inference_steps=steps,
                guidance_scale=0.0,
                generator=generator,
            ).images[0]
            torch.cuda.synchronize()
            elapsed = time.perf_counter() - t0

            image.save(output_path)
            write_response(
                proto_out,
                True,
                {
                    "ok": True,
                    "output_path": output_path,
                    "width": width,
                    "height": height,
                    "steps": steps,
                    "seed": seed,
                    "elapsed_sec": round(elapsed, 2),
                },
            )
        except Exception as exc:
            write_response(proto_out, False, {"ok": False, "error": str(exc)})


if __name__ == "__main__":
    main()
