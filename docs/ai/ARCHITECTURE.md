# SparkyEdit architecture (hand written)

Level 1 map. Facts about *structure* (which file, which type) come from `generated/`; this file explains how the pieces connect and why.

## 1. Layers and who may call whom
```
Features/Panels/*, Features/Windows, Features/Shared   UI, input, services (Avalonia)
        |  calls
TimelinePanel/Core  (TimelineEditor, ChangeTracker, History)   the edit model: Timeline, Track, Clip, Transition, Marker
AssetPanel/Core     (asset pool)                               media, text, model, roto, track, depth assets
        |  read on the UI thread, copied into immutable plans
PlaybackPipeline/FrameScheduling   PlaybackEngine, ClipResolver, LayerDecoder, PreviewWorker, TimelinePrewarmer
PlaybackPipeline/SceneComposition  SceneBuilder -> RenderScene (what to draw), particles, text, glTF, motion blur, physics inputs
PlaybackPipeline/GpuRendering      DiligentRenderer (C# wrapper), RenderThread, RenderBackend (D3D12 with D3D11 fallback on Windows; Vulkan on Linux)
PlaybackPipeline/VideoAndImageDecoding   VideoDecoderService, GpuVideoDecoder, texture caches
PlaybackPipeline/AudioOutput       AudioPlan -> AudioMixer -> AudioEngine (WASAPI on Windows) / NativeAudioIO (miniaudio on Linux) and AudioMixdown (export): one mixer for both
        |  P/Invoke
Native/SceneRenderer   Native/VideoDecoder   Native/AudioIO (miniaudio)   Native/AudioRT (CUDA)  + Tracker
```
Dependencies point downward. Lower layers never reference panels, with the known exceptions visible in `generated/deps.md` (e.g. the pipeline references `SparkyEdit.TimelinePanel` and `ViewerPanel` types). Check `deps.md` before adding a new upward reference.

## 2. A panel's internal shape
`Blueprint/` = interfaces, data shapes, rules (read the banner comment first). `Core/` = implementation of those contracts, no UI. `Features/` = views, input, commands on top of Core. The Timeline panel is the reference implementation of this split; smaller panels are flatter.

## 3. One edit, end to end
1. UI input (`Timeline.Input.cs`, a panel control, the script API, or an MCP tool) calls a command / operation.
2. The operation runs inside `TimelineEditor.Track(...)` (`Core/Engine.cs`): changes are collected by `ChangeTracker`, then closed as ONE `HistoryEntry` of before/after snapshots.
3. Closing the scope emits a `StateChange`; `SyncManager` and the canvas / headers / effect controls refresh from it. Panels do not poll.
4. Playback / preview then plans frames again from the changed model (`PlaybackManager`, `PlaybackEngine`; a `PlannedFrame` carries the model `Version` it was built from). See section 4.
Undo/redo apply the stored before/after side inside a scope with recording suppressed, so they refresh the UI through the same path.

## 4. One frame, end to end (preview)
1. `PlaybackEngine` (UI thread) resolves the clips at a frame (`ClipResolver`, including transitions), builds a `RenderScene` with `SceneBuilder`, and copies what the decoder needs into `LayerSource` objects. The result is an immutable `PlannedFrame`.
2. A worker (`PreviewWorker` / decode loop) decodes each layer through `VideoDecoderService` -> `VideoDecoder`. On Windows, decoding is D3D11VA and pictures stay on the GPU via NT handle (zero copy). On Linux (`VideoDecoder_Linux.cpp`), decoding tries NVDEC, then VAAPI, then CPU, outputting BGRA/NV12/I420 pictures uploaded to Vulkan.
3. `RenderThread` draws the `RenderScene` with `DiligentRenderer` -> `SceneRenderer.dll`: layers, effect chains split into passes, 3D, particles, shadows, then presents.
4. Export reuses the same scene building and renderer, with `AudioMixdown` for sound (the mixer is shared with live playback, so what you hear is what is exported).
Why plans are copied: the decode and render threads must never read the live timeline while the user edits it.

## 5. Content is data
Effects (`Effects/**/*.speffect` + `.hlsl`), transitions (`Transitions/**/*.sptrans` + `.hlsl`) and particles (`Particles/**/*.spparticle`) are copied next to the exe by `SparkyEdit.csproj` and scanned by `EffectLibrary`, `TransitionLibrary`, `ParticleLibrary`. User and AI made ones live in the user data folder (`%AppData%\SparkyEdit\{Effects,Transitions,Particles}` on Windows; XDG config/data on Linux via `SparkyPaths`), with AI creations in the `AI` sub folder. `generated/content_catalog.md` lists them all.

## 6. AI surfaces
- Out-of-process Python workers for models (TTS, depth, SAM roto + MatAnyone-E matting, transcription + CrisperWhisper verbatim, image generation, vocal isolation, RIFE slow-mo, CPU Silero VAD), one process each, JSON over pipes; `AiModelManager` allows one resident model at a time.
- The scripting API `Sparky` (`Features/Panels/ScriptPanel/Api`): scripts run on a background thread and reach the model only via `Ui.Run`. Used by the in-app assistant and by MCP `run_script`.
- The MCP server (`Features/Mcp`, `http://127.0.0.1:47600/mcp`, loopback only): 59 tools (full mode; 13 in simple mode) to inspect, edit (via scripts), screenshot, listen, create effects / models / images, export.

## 7. Cross-language boundaries (where agents get lost)
| Boundary | C# side | Other side | Contract |
|---|---|---|---|
| Renderer | `GpuRendering/DiligentRenderer*.cs` | `Native/SceneRenderer/` (`SR_*` exports; `Api/VkAdapterLookup.cpp` on Linux) | `generated/pinvoke.md` |
| Decoder | `VideoAndImageDecoding/*`, `LayerDecoder.cs` | `Native/VideoDecoder/` (`VideoDecoder_Linux.cpp` on Linux; `SRLayout` must match `PictureLayoutOf`) | `generated/pinvoke.md` |
| Audio I/O | `AudioOutput/NativeAudioIO.cs` | `Native/AudioIO/AudioIO.h` (`AIO_API`) | `generated/pinvoke.md` |
| 3D audio | `AudioOutput/Spatial/NativeAudioRT.cs` (struct mirrors, pack 4) | `Native/AudioRT/AudioRT.h` | struct layouts must match byte for byte |
| Tracker | `Features/Tracking/NativeTracker.cs` | native tracker (`Tracker.h`) | `generated/pinvoke.md` |
| AI workers | `PythonJsonWorker` and the `*Client.cs` files | `*_worker.py` next to each panel | 4 byte ASCII handshake, then length prefixed UTF-8 JSON packets |
| Shaders | `EffectLibrary` parses `.speffect` | `.hlsl` + `Native/SceneRenderer/Shaders/LayerShaders.h` | `docs/writing-effects.md` |
| Python references | `Dev/SelfTests/*` | `Dev/Reference/*.py`, `tests/*.py` | numbers must agree (motion code is checked against a Python reference) |
