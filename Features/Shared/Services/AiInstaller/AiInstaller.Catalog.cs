namespace SparkyEdit.Features;

using System;
using System.Collections.Generic;

/// <summary>
/// Pinned, self-contained package specifications for SparkyEdit's 8 optional local AI workers.
/// Each spec installs into its own isolated <c>uv</c> virtual environment with no dependency on system Python or Git.
/// </summary>
public static class AiPackageCatalog
{
    private static AiWeightTarget HfSnapshot(
        string repoId,
        string? localSubdir = null,
        string[]? ignorePatterns = null,
        string[]? allowPatterns = null) =>
        new("hf_snapshot", RepoId: repoId, LocalSubdir: localSubdir, IgnorePatterns: ignorePatterns, AllowPatterns: allowPatterns);

    private static AiWeightTarget HfFile(
        string repoId,
        string filename,
        string? localSubdir = null,
        string? destRelativePath = null) =>
        new("hf_file", RepoId: repoId, Filename: filename, LocalSubdir: localSubdir, DestRelativePath: destRelativePath);

    private static AiWeightTarget HttpFile(string url, string destRelativePath) =>
        new("http_file", Url: url, DestRelativePath: destRelativePath);

    public static IReadOnlyList<AiPackageSpec> All { get; } =
    [
        new AiPackageSpec(
            Id: AiPackageId.Roto,
            Title: "Smart Roto",
            ModelName: "SAM-MT",
            Description: "Brush or click objects to cut them out and automatically track masks frame-by-frame.",
            PythonVersion: "3.12",
            EstimatedSizeGb: 2.4,
            MinVramGb: 4,
            NvidiaOnly: false,
            MinComputeCap: 0,
            RepoZipUrl: "https://github.com/FudanCVL/SAM-MT/archive/55952679e062feb05004b598bb835d4a7a8205a1.zip",
            RepoSysPathSubdirs: [""],
            TorchPackages: ["torch==2.8.0", "torchvision==0.23.0"],
            PipPackages:
            [
                "numpy>=1.26,<3",
                "tqdm",
                "hydra-core>=1.3.2",
                "omegaconf>=2.3.0",
                "iopath>=0.1.10",
                "scipy",
                "matplotlib",
                "opencv-python-headless",
                "pillow",
                "timm>=1.0.0",
                "huggingface-hub>=0.25",
            ],
            Weights:
            [
                HfFile("FudanCVL/SAM-MT", "checkpoints/sam-mt.pt", localSubdir: "repo"),
            ],
            SmokeTestCode: "import torch, numpy; from sam2.build_sam import build_sam2_video_predictor",
            RequiredFiles: ["repo/checkpoints/sam-mt.pt"],
            UsesRepoDir: true),

        new AiPackageSpec(
            Id: AiPackageId.VocalIsolator,
            Title: "Vocal Isolator",
            ModelName: "Inworld Voice Isolator",
            Description: "Separate clean dialogue from background music, crowd noise, and room ambience.",
            PythonVersion: "3.12",
            EstimatedSizeGb: 1.6,
            MinVramGb: 4,
            NvidiaOnly: false,
            MinComputeCap: 0,
            RepoZipUrl: "https://github.com/inworld-ai/voice-isolator/archive/c73b3fab81a870410cbac50d2f05f25edc4d10aa.zip",
            RepoSysPathSubdirs: ["src"],
            TorchPackages: ["torch==2.8.0", "torchaudio==2.8.0"],
            PipPackages:
            [
                "numpy",
                "soundfile",
                "safetensors",
                "huggingface-hub>=0.25",
            ],
            Weights:
            [
                HfSnapshot("inworld/voice-isolator"),
            ],
            SmokeTestCode: "import torch, soundfile; from inworld import voice_isolation",
            RequiredFiles: ["repo/src/inworld/voice_isolation/__init__.py"],
            UsesRepoDir: true),

        new AiPackageSpec(
            Id: AiPackageId.Depth,
            Title: "Depth Map",
            ModelName: "Depth Pro 2",
            Description: "Generate smooth, temporally stabilized depth maps for 3D effects, bokeh, and parallax.",
            PythonVersion: "3.12",
            EstimatedSizeGb: 3.8,
            MinVramGb: 6,
            NvidiaOnly: false,
            MinComputeCap: 0,
            RepoZipUrl: "https://github.com/apple-aiml-research/ml-depth-pro-2/archive/aa389cbb0b74341664ed663a0966c859905cd6c0.zip",
            RepoSysPathSubdirs: ["src"],
            TorchPackages: ["torch==2.8.0", "torchvision==0.23.0"],
            PipPackages:
            [
                "av>=14.1",
                "click",
                "huggingface-hub>=1.0",
                "matplotlib",
                "numpy",
                "opencv-python-headless",
                "pillow>=11.3",
                "pillow-heif",
                "timm>=1.0.27,<1.1",
            ],
            Weights:
            [
                HttpFile("https://ml-site.cdn-apple.com/models/depth-pro-2/depthpro2-s-bgcc6f8bg3.pt", "repo/checkpoints/depthpro2-s-bgcc6f8bg3.pt"),
                HttpFile("https://ml-site.cdn-apple.com/models/depth-pro-2/depthpro2-fov-ew55zg4kq7.pt", "repo/checkpoints/depthpro2-fov-ew55zg4kq7.pt"),
            ],
            SmokeTestCode: "import torch, cv2, numpy, PIL; from depth_pro_2 import PRESETS, create_model_and_transforms",
            RequiredFiles:
            [
                "repo/src/depth_pro_2/__init__.py",
                "repo/checkpoints/depthpro2-s-bgcc6f8bg3.pt",
                "repo/checkpoints/depthpro2-fov-ew55zg4kq7.pt",
            ],
            UsesRepoDir: true),

        new AiPackageSpec(
            Id: AiPackageId.Tts,
            Title: "Text to Speech",
            ModelName: "IndexTTS-2.5",
            Description: "Synthesize expressive voiceovers with reference voice cloning and emotion control.",
            PythonVersion: "3.11",
            EstimatedSizeGb: 6.5,
            MinVramGb: 6,
            NvidiaOnly: false,
            MinComputeCap: 0,
            RepoZipUrl: "https://github.com/index-tts/index-tts/archive/d9e41aac89fd00b3d71497fddb287b7f24613712.zip",
            RepoSysPathSubdirs: [""],
            TorchPackages: ["torch==2.8.0", "torchaudio==2.8.0"],
            PipPackages:
            [
                "accelerate==1.8.1",
                "cn2an==0.5.22",
                "cython==3.0.7",
                "descript-audiotools==0.7.2",
                "einops>=0.8.1",
                "ffmpeg-python==0.2.0",
                "fugashi>=1.2.0",
                "unidic-lite>=1.0.0",
                "g2p-en==2.1.0",
                "jieba==0.42.1",
                "json5==0.10.0",
                "keras==2.9.0",
                "librosa==0.10.2.post1",
                "matplotlib==3.10.0",
                "modelscope==1.27.0",
                "munch==4.0.0",
                "numba==0.63.0",
                "numpy==2.2.6",
                "omegaconf>=2.3.0",
                "opencv-python-headless==4.9.0.80",
                "pandas==2.3.2",
                "safetensors==0.5.2",
                "sentencepiece>=0.2.1",
                "tensorboard==2.20.0",
                "textstat>=0.7.10",
                "tokenizers==0.21.0",
                "requests>=2.28",
                "tqdm>=4.67.1",
                "transformers==4.52.1",
                "openai-whisper>=20231117",
                "wetext>=0.0.9",
                "huggingface-hub>=0.25,<1.0",
            ],
            Weights:
            [
                HfSnapshot("IndexTeam/IndexTTS-2.5", localSubdir: "repo/checkpoints"),
                HfSnapshot("facebook/w2v-bert-2.0", localSubdir: "repo/checkpoints/hf_cache/w2v-bert-2.0"),
                HfFile("funasr/campplus", "campplus_cn_common.bin", destRelativePath: "repo/checkpoints/hf_cache/campplus_cn_common.bin"),
                HfSnapshot("nvidia/bigvgan_v2_22khz_80band_256x", localSubdir: "repo/checkpoints/hf_cache/bigvgan", allowPatterns: ["config.json", "bigvgan_generator.pt"]),
                HfFile("amphion/MaskGCT", "semantic_codec/model.safetensors", destRelativePath: "repo/checkpoints/hf_cache/semantic_codec_model.safetensors"),
            ],
            SmokeTestCode: "import torch; from indextts.infer_v2_5 import IndexTTS2",
            RequiredFiles:
            [
                "repo/checkpoints/config.yaml",
                "repo/checkpoints/gpt.pth",
                "repo/checkpoints/hf_cache/campplus_cn_common.bin",
                "repo/checkpoints/hf_cache/bigvgan/bigvgan_generator.pt",
            ],
            UsesRepoDir: true),

        new AiPackageSpec(
            Id: AiPackageId.Transcribe,
            Title: "Transcription & Captions",
            ModelName: "Qwen3-ASR + ForcedAligner",
            Description: "Word-accurate speech-to-text captions with optional multi-speaker separation.",
            PythonVersion: "3.11",
            EstimatedSizeGb: 5.8,
            MinVramGb: 6,
            NvidiaOnly: false,
            MinComputeCap: 0,
            RepoZipUrl: null,
            RepoSysPathSubdirs: [],
            TorchPackages: ["torch==2.8.0", "torchaudio==2.8.0", "torchvision==0.23.0"],
            PipPackages:
            [
                "transformers==4.57.6",
                "qwen-asr==0.0.6",
                "clearvoice==0.1.2",
                "accelerate==1.12.0",
                "tokenizers==0.22.2",
                "huggingface-hub==0.36.2",
                "librosa==0.10.2.post1",
                "soundfile",
                "numpy==1.26.4",
                "scipy",
                "safetensors",
                "einops",
                "pyyaml",
                "rotary-embedding-torch",
                "modelscope",
            ],
            Weights:
            [
                HfSnapshot("Qwen/Qwen3-ASR-1.7B", localSubdir: "repo/checkpoints/Qwen3-ASR-1.7B"),
                HfSnapshot("Qwen/Qwen3-ForcedAligner-0.6B", localSubdir: "repo/checkpoints/Qwen3-ForcedAligner-0.6B"),
                HfSnapshot("alibabasglab/MossFormer2_SS_16K", localSubdir: "repo/checkpoints/MossFormer2_SS_16K"),
            ],
            SmokeTestCode: "import torch, librosa, soundfile; from qwen_asr import Qwen3ASRModel",
            RequiredFiles:
            [
                "repo/checkpoints/Qwen3-ASR-1.7B/config.json",
                "repo/checkpoints/Qwen3-ForcedAligner-0.6B/config.json",
            ],
            UsesRepoDir: true),

        new AiPackageSpec(
            Id: AiPackageId.Verbatim,
            Title: "Verbatim Transcription",
            ModelName: "CrisperWhisper 2.0",
            Description: "Keeps ums, stutters and false starts so they can be cut. Model weights are for non-commercial use only (Nyra Health license).",
            PythonVersion: "3.11",
            EstimatedSizeGb: 9.0,
            MinVramGb: 8,
            NvidiaOnly: false,
            MinComputeCap: 0,
            RepoZipUrl: null,
            RepoSysPathSubdirs: [],
            TorchPackages: ["torch==2.8.0"],
            PipPackages: ["crisperwhisper[transformers]==2.1.0"],
            Weights:
            [
                HfSnapshot("nyralabs/CrisperWhisper2.0_large", localSubdir: "repo/checkpoints/CrisperWhisper2.0_large"),
            ],
            SmokeTestCode: "import torch; from crisperwhisper import CrisperWhisperModel",
            RequiredFiles: ["repo/checkpoints/CrisperWhisper2.0_large/model.safetensors"],
            UsesRepoDir: true),

        new AiPackageSpec(
            Id: AiPackageId.ImageGen,
            Title: "Image Generation",
            ModelName: "Krea-2-Turbo (W4A4)",
            Description: "Generate high-detail images and assets from text prompts in seconds.",
            PythonVersion: "3.12",
            EstimatedSizeGb: 8.4,
            MinVramGb: 8,
            NvidiaOnly: true,
            MinComputeCap: 7.5,
            RepoZipUrl: null,
            RepoSysPathSubdirs: [],
            TorchPackages: ["torch==2.8.0", "torchvision==0.23.0"],
            PipPackages:
            [
                OperatingSystem.IsWindows()
                    ? "https://github.com/nunchaku-tech/nunchaku/releases/download/v1.2.1/nunchaku-1.2.1+cu12.8torch2.8-cp312-cp312-win_amd64.whl"
                    : "https://github.com/nunchaku-tech/nunchaku/releases/download/v1.2.1/nunchaku-1.2.1+cu12.8torch2.8-cp312-cp312-linux_x86_64.whl",
                "https://github.com/huggingface/diffusers/archive/43e30028af5120d8b0868cb6975b9fad39cc4fab.zip",
                "transformers==5.23.0",
                "accelerate>=1.10",
                "safetensors",
                "huggingface-hub>=1.0",
                "tokenizers",
                "sentencepiece",
                "protobuf",
                "pillow",
                "einops",
                "peft",
                "numpy",
            ],
            Weights:
            [
                HfFile("felipesztutman/Krea-2-Turbo-W4A4-Nunchaku", "svdq-int4_r32-krea-2-turbo.safetensors"),
                HfSnapshot("krea/Krea-2-Turbo", ignorePatterns: ["transformer/*", "turbo.safetensors", "images/*"]),
                HttpFile("https://raw.githubusercontent.com/sztlink/krea2-nunchaku/8afa8037f21f7e8bec9d9dd79d346c552eb8492d/nunchaku/models/transformers/transformer_krea2.py", "patches/nunchaku/models/transformers/transformer_krea2.py"),
                HttpFile("https://raw.githubusercontent.com/sztlink/krea2-nunchaku/8afa8037f21f7e8bec9d9dd79d346c552eb8492d/nunchaku/models/attention_processors/krea2.py", "patches/nunchaku/models/attention_processors/krea2.py"),
            ],
            SmokeTestCode: "import torch; from diffusers import Krea2Pipeline; from nunchaku.models.transformers.transformer_krea2 import NunchakuKrea2Transformer2DModel",
            RequiredFiles: [],
            UsesRepoDir: false,
            GatedRepoId: "krea/Krea-2-Turbo",
            PostInstallCode:
                """
                import os, shutil, nunchaku
                root = os.path.dirname(nunchaku.__file__)
                shutil.copy2("patches/nunchaku/models/transformers/transformer_krea2.py", os.path.join(root, "models", "transformers", "transformer_krea2.py"))
                shutil.copy2("patches/nunchaku/models/attention_processors/krea2.py", os.path.join(root, "models", "attention_processors", "krea2.py"))
                init_p = os.path.join(root, "models", "transformers", "__init__.py")
                line = "from .transformer_krea2 import NunchakuKrea2Transformer2DModel"
                with open(init_p, "r", encoding="utf-8") as f:
                    txt = f.read()
                if line not in txt:
                    with open(init_p, "a", encoding="utf-8") as f:
                        f.write("\n" + line + "\n")
                """),

        new AiPackageSpec(
            Id: AiPackageId.SlowMo,
            Title: "AI Slow-Mo",
            ModelName: "RIFE v4.6",
            Description: "Generate smooth AI-interpolated frames for slow motion and speed ramps.",
            PythonVersion: "3.12",
            EstimatedSizeGb: 2.2,
            MinVramGb: 4,
            NvidiaOnly: false,
            MinComputeCap: 0,
            RepoZipUrl: null,
            RepoSysPathSubdirs: [],
            TorchPackages: ["torch==2.8.0", "torchvision==0.23.0"],
            PipPackages:
            [
                "numpy>=1.26,<3",
                "opencv-python-headless",
                "huggingface-hub>=0.25",
            ],
            Weights:
            [
                HfFile("mkulyma/nightingale-models", "rife-v4.6/flownet.pkl", destRelativePath: "weights/flownet.pkl"),
            ],
            SmokeTestCode: "import torch, cv2, numpy",
            RequiredFiles: ["weights/flownet.pkl"],
            UsesRepoDir: false),
    ];

    public static AiPackageSpec? TryGet(string? id)
    {
        if (string.IsNullOrWhiteSpace(id))
            return null;
        foreach (AiPackageSpec spec in All)
        {
            if (string.Equals(spec.Id, id, StringComparison.OrdinalIgnoreCase))
                return spec;
        }
        return null;
    }
}
