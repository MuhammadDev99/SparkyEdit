<div align="center">
  <img src="Assets/SparkyEdit_logo_128.png" alt="SparkyEdit Logo" width="96" height="96" />
  <h1>SparkyEdit</h1>
  <p>
    <strong>Native, GPU-accelerated 2D &amp; 3D video editor for Windows and Linux.</strong>
  </p>
  <p>
    <a href="https://sparkyedit.com">Website</a> ·
    <a href="https://sparkyedit.com/download">Download</a> ·
    <a href="https://www.youtube.com/@SparkyEditOfficial">YouTube</a> ·
    <a href="https://discord.gg/TdQW9dKHaT">Discord</a>
  </p>
  <br />
  <img src="Assets/promo/sparkyedit-app.webp" alt="SparkyEdit dark studio interface showing Effect Controls, AI Rotoscoping Viewer, 3D Scene Viewer, and multi-track timeline" width="100%" />
</div>

---

SparkyEdit is a native desktop video editor built with **C# (.NET 10, Avalonia 12)**, a **C++ / CUDA native engine** (Diligent Engine Direct3D 12 / Direct3D 11 / Vulkan, FFmpeg hardware decoding, miniaudio), **HLSL/GLSL shaders**, and **local Python AI workers**.

Zero watermarks, zero subscriptions, and no cloud lock-in.

## Showcase

<table>
  <tr>
    <td align="center" width="33%">
      <img src="Assets/promo/audio-reactive.webp" alt="Audio-Reactive &amp; Parameter Linking" width="100%" />
      <br /><sub><strong>Audio-Reactive &amp; Linking</strong></sub>
    </td>
    <td align="center" width="33%">
      <img src="Assets/promo/image-gen.webp" alt="Local AI Image Generation" width="100%" />
      <br /><sub><strong>Local AI Image Generation</strong></sub>
    </td>
    <td align="center" width="33%">
      <img src="Assets/promo/particles.webp" alt="3D Particle Library" width="100%" />
      <br /><sub><strong>3D Particle Library</strong></sub>
    </td>
  </tr>
  <tr>
    <td align="center" width="33%">
      <img src="Assets/promo/tracking.webp" alt="Motion Tracking &amp; Callouts" width="100%" />
      <br /><sub><strong>Motion Tracking &amp; Callouts</strong></sub>
    </td>
    <td align="center" width="33%">
      <img src="Assets/promo/sky-weather.webp" alt="3D Sky, Weather &amp; Lighting" width="100%" />
      <br /><sub><strong>3D Sky, Weather &amp; Lighting</strong></sub>
    </td>
    <td align="center" width="33%">
      <img src="Assets/promo/physics.webp" alt="Rigid-Body 3D Physics" width="100%" />
      <br /><sub><strong>Rigid-Body 3D Physics</strong></sub>
    </td>
  </tr>
</table>

## Highlights

- **Cross-Platform GPU Engine**
  - **Windows:** Direct3D 12 / Direct3D 11 rendering, D3D11VA zero-copy hardware decoding, WASAPI audio.
  - **Linux:** Vulkan rendering, NVDEC / VAAPI / CPU decoding, miniaudio output, and portable `x86_64` AppImage packaging.
- **Unified 2D & 3D Multi-Track Timeline**
  - Up to 512 unified tracks supporting video, audio, images, rich text, 3D models, adjustment layers, particles, sequences, sub-projects, and `.spcustom` worlds.
  - 3D Scene Viewer with fly-camera HUD, viewport gizmos, rigid-body 3D physics, sky/weather lighting, and OpenTimelineIO (OTIO) interchange.
- **Dockable Studio Workspace**
  - Customizable panel layouts with Color Grading, real-time Video Scopes, Audio Mixer with LUFS metering, 3D Spatial Audio, and a background Export Queue with subtitle export.
- **97+ HLSL Effects, 30+ Transitions & 28+ 3D Particle Presets**
  - Data-driven `.speffect`, `.sptrans`, and `.spparticle` packages — drop in a file to add an effect, transition, or particle preset.
- **Built-in Local AI Studio**
  - Single-model VRAM management with one-click weight installation: Roto / SAM masking, motion tracking, Depth Pro 2 maps, transcription, TTS, local image generation, vocal isolation, and silence cutting.
- **C# Scripting & Built-in MCP Server**
  - Integrated C# `Sparky` scripting API and a loopback MCP server (`http://127.0.0.1:47600/mcp`) so AI assistants can inspect, script, preview, and export timelines. (See [`MCP_README.md`](MCP_README.md).)

---

## Architecture

```text
UI (Avalonia 12, .NET 10)   Features/Panels/ · Features/Windows/ · Features/Shared/
        │
        ▼
Timeline & Asset Model      Timeline / Track / Clip / Transition / AssetPool
        │
        ▼
Playback Pipeline           FrameScheduling -> SceneComposition -> GpuRendering (DiligentRenderer)
        │  P/Invoke
        ▼
Native C++ / CUDA Layer     SceneRenderer (D3D12/D3D11/Vulkan) · VideoDecoder (FFmpeg) · AudioIO · AudioRT
Python AI Workers           Isolated per-model worker processes over JSON pipes
Content (Data-Driven)       Effects/*.speffect · Transitions/*.sptrans · Particles/*.spparticle
```

For deeper developer documentation, see [`CLAUDE.md`](CLAUDE.md), [`docs/ai/CAPABILITIES.md`](docs/ai/CAPABILITIES.md), and [`docs/ai/INVARIANTS.md`](docs/ai/INVARIANTS.md).

---

## Building from Source

### Prerequisites

- [.NET 10 SDK](https://dotnet.microsoft.com/)
- Python 3.10+
- CMake + C++20 compiler (MSVC on Windows; GCC/Clang on Linux) and native dependencies under `Native/ThirdParties`

### 1. Build Native Libraries

```bash
python BuildDlls.py
```

### 2. Build & Run SparkyEdit

```bash
python run.py
```

Useful flags:
- `python run.py --no-run` — build without launching the editor
- `python run.py --skip-native` — skip native library checks
- `python run.py --config Debug` — build in Debug configuration

### 3. Packaging

- **Windows Installer (Inno Setup):**
  ```bash
  python tools/build_installer.py
  ```
- **Linux AppImage:**
  ```bash
  python3 tools/build_linux_appimage.py
  ```

---

## Testing

Run the unified test runner or individual headless self-tests:

```bash
# Fast test suite
python tools/run_tests.py --fast

# Headless binary self-tests (example)
SparkyEdit --scene-test
SparkyEdit --easing-test
SparkyEdit --motion-test
```

See [`docs/ai/subsystems/build-and-test.md`](docs/ai/subsystems/build-and-test.md) for the full test matrix.

---

## Community

- **Website & Downloads:** [sparkyedit.com](https://sparkyedit.com)
- **YouTube:** [@SparkyEditOfficial](https://www.youtube.com/@SparkyEditOfficial)
- **Discord:** [Join the SparkyEdit Discord](https://discord.gg/TdQW9dKHaT)

---

## License

SparkyEdit is licensed under the [MIT License](LICENSE).
