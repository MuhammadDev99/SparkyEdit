# SparkyEdit - orientation for AI agents

Read this file first. It is short on purpose. Everything deeper is one step away and listed in "Where to look".

## What it is
SparkyEdit is a Windows + Linux video editor (multi-track timeline, 2D + 3D clips, shader effects, transitions, particles, text, audio, local AI tools).
About 370k lines (excluding `devout/`): C# (Avalonia 12, .NET 10, `net10.0-windows` on Windows / `net10.0` on Linux), a native C++ layer (renderer, decoder, audio), Python AI workers, HLSL effects.
It also exposes itself to AI clients through an MCP server and a C# scripting API (`Sparky`).

## Architecture in one screen
```
UI (Avalonia)         Features/Panels/<Panel>/   Blueprint/ (contracts)  Core/ (operations)  Features/ (UI + input)
   |                  Features/Shared, Features/Windows, Features/Mcp, Features/Tracking, Features/Paths
   | edits go through TimelineEditor, inside one tracked scope = one undo step
   v
Model                 Timeline / Track / Clip / Transition (Features/Panels/TimelinePanel/Core), asset pool (AssetPanel/Core)
   | PlaybackManager -> PlaybackEngine plans frames on the UI thread
   v
PlaybackPipeline/     FrameScheduling -> SceneComposition (SceneBuilder -> RenderScene) -> GpuRendering (DiligentRenderer: D3D12/D3D11 on Windows, Vulkan on Linux; RenderThread)
   |                  VideoAndImageDecoding, AudioOutput, Physics
   v  P/Invoke        (see docs/ai/generated/pinvoke.md)
Native/               SceneRenderer (Diligent: D3D12/D3D11/Vulkan), VideoDecoder (FFmpeg: D3D11VA on Windows; NVDEC/VAAPI/CPU on Linux), AudioIO (miniaudio), AudioRT (CUDA, optional)
Python workers        one process per AI model, JSON over pipes (TTS, depth, roto/SAM + MatAnyone-E, transcribe + CrisperWhisper, image gen, vocal isolation, RIFE slow-mo, Silero VAD)
Content (data)        Effects/*.speffect + .hlsl, Transitions/*.sptrans + .hlsl, Particles/*.spparticle
```
Window layout (`MainWindow.cs`): dock workspace (`DockWorkspaceManager`) under `TopBar`, with Viewer and Timeline always present and tool panels (Assets, Effects, Effect Controls, Transitions, Materials, Web Images, AI panels, Scene Viewer, etc.) toggled from the top bar.

## Rules that bite (full list: docs/ai/INVARIANTS.md)
1. Only the UI thread touches the timeline model, the asset pool and `ChangeTracker`. Scripts and workers hop in through `Ui.Run`.
2. `RenderThread` is the only thread that calls the GPU renderer. Use `RenderThread.Post` (no wait) or `Invoke` (wait); never lock around GPU calls.
3. Every model edit must run inside `TimelineEditor.Track(...)`. No scope = no undo entry and no UI sync.
4. `.sparky` files go through DTOs (`Save.Blueprint.cs`, `SparkyMapper`). Never rename an enum member, effect id, or parameter key without a migration: names are the file format.
5. A native export change needs the C# `[DllImport]` change in the same commit, plus `python BuildDlls.py` (builds `.dll` on Windows or `.so` on Linux) and a C# build. Check `docs/ai/generated/pinvoke.md`.
6. Effects, transitions and particles are data files: adding a file adds the feature. Do not hard-code them.
7. At most one AI model is resident in VRAM at a time (`AiModelManager`).
8. Files under `SceneRenderer_shaders/` are compiler dumps, not source. Never edit or read them to learn how effects work.

## Where to look (routing table)
| I need to... | Go to |
|---|---|
| see all features, capabilities, limits, and unwired code | `docs/ai/CAPABILITIES.md` |
| find class / method X | `grep -w X docs/ai/generated/symbols.tsv` |
| see everything in a module | `docs/ai/generated/files/<module with / as _>.md` |
| change a timeline edit (move, trim, split, ripple...) | `Features/Panels/TimelinePanel/Core/Operations/<Clip|Timeline|...>/<Verb>.cs` (e.g. `Clip/Delete.cs`, `Clip/Split.cs`; `ClipOperations` is one partial class, so `grep -F "Operations/Clip/" docs/ai/generated/symbols.tsv`); doc: `docs/ai/subsystems/timeline-and-history.md` |
| change undo/redo behaviour | `Core/ChangeTracker.cs`, `Core/History.cs`, banner in `Core/Blueprint/History.cs` |
| change timeline drawing / mouse input | `Features/Panels/TimelinePanel/Features/Timeline/` (canvas, `Timeline.Input.cs`, `TimelineSceneBuilder`) |
| change what is drawn for a frame | `PlaybackPipeline/SceneComposition/SceneBuilder.cs`; doc: `docs/ai/subsystems/playback-and-rendering.md` |
| change decoding / playback timing | `PlaybackPipeline/FrameScheduling/`, `VideoAndImageDecoding/` |
| change GPU rendering, passes, effects chains | `PlaybackPipeline/GpuRendering/`, `Native/SceneRenderer/`; docs `docs/renderer-architecture/*.md` |
| add / change an effect, transition, particle | `Effects/`, `Transitions/`, `Particles/`; doc: `docs/ai/subsystems/content-effects-transitions-particles.md` |
| add a native function | `docs/ai/subsystems/native-boundary.md` |
| change save/load, project file | `Features/Shared/Services/SaveService/`; doc: `docs/ai/subsystems/save-and-settings.md` |
| add an MCP tool or script API call | `docs/ai/subsystems/mcp-and-scripting.md` (several files must stay in sync) |
| touch an AI panel (TTS, depth, roto, transcribe, image gen) | `docs/ai/subsystems/ai-workers.md` |
| change custom clips (`.spcustom` worlds), their manifest, params or what the editor sends them | `docs/ai/subsystems/custom-clip-contract.md` (the contract; check a clip with `--validate-custom`) |
| audio mixing, 3D audio, waveforms | `PlaybackPipeline/AudioOutput/`, `Native/AudioRT/`; doc: `docs/ai/subsystems/audio.md` |
| tracking, paths, roto | `Features/Tracking`, `Features/Paths`, `Features/Panels/RotoPanel`; doc: `docs/ai/subsystems/tracking-paths-roto.md` |
| find which panel owns a feature | `docs/ai/subsystems/panels-map.md` |
| Linux / X11 surface, GPU selection | `Features/Shared/Services/Platform/` (`LinuxX11`, `VeldridSurfaceTarget`), `Features/Shared/Services/GpuService/` (`GpuCatalog`), `Native/SceneRenderer/Api/VkAdapterLookup.cpp`, `Native/VideoDecoder/VideoDecoder_Linux.cpp` |
| build, run, test | `docs/ai/subsystems/build-and-test.md` |
| an environment switch | `docs/ai/generated/envvars.md` |
| the codebase's own design contracts | `docs/ai/generated/design_notes.md` (read the banner of the area before editing it) |

## How to work here
- Locate with the symbol index (always filter, e.g. `grep -F "Clip/Delete.cs:" symbols.tsv` or `awk -F'\t' '$2=="Delete"'`; a bare class name can return hundreds of lines), read only the 2-5 files the task touches, then edit. Do not read whole modules.
- Panels keep to `Blueprint/` -> `Core/` -> `Features/`. Put logic in Core, UI and input in Features, shapes and rules in Blueprint.
- Verify with the narrowest check: a `--xxx-test` self test (`docs/ai/generated/selftests.md`), `python tools/run_tests.py --fast`, the Python tests in `tests/` and `Dev/Reference/`, then `python run.py --no-run`.
- Large partial classes are split by suffix (`DiligentRenderer.*.cs`, `CameraViewerWindow.*.cs`): grep all parts.

## Keeping this documentation true
- `docs/ai/generated/` is machine made: run `python tools/gen_ai_index.py` after structural changes (`--check` in CI / pre-commit). Never edit it by hand.
- Hand-written docs live in `CLAUDE.md` and `docs/ai/`. If you change a rule, path or flow they describe, change the doc in the same commit.
- Statements in these docs marked "(unverified)" were not confirmed against a build; confirm before relying on them.
