# Playback and rendering pipeline

**Where:** `PlaybackPipeline/` (33.9k lines C#) + `Native/SceneRenderer/` (30.3k lines C++).

| Stage | Files |
|---|---|
| Plan a frame (UI thread) | `FrameScheduling/PlaybackEngine.cs` (`PlannedFrame`), `ClipResolver.cs` (clip + transition phase at a frame), `ProjectPlan.cs` (nested project clips), `TimelinePrewarmer.cs` (pre-warm while paused / scrubbing) |
| Describe what to draw | `SceneComposition/SceneBuilder.cs` -> `RenderScene.cs`; `ScenePolicy.cs`, `SceneCamera.cs`, `SceneEnvironment.cs`, `SceneSky.cs`, `BlendModes.cs`, `EffectReach.cs` |
| Content types | text (`TextRasterizer*`, `TextShaping`, `TextBidi`), models (`GltfLoader`, `ModelSkeleton`), particles (`ParticleRenderer`, `ParticleLibrary`, `ParticleEmitterGpu`), motion blur (`MotionBlurMotion`, `AutoMotionBlur`), handheld (`HandheldOffset`), `Physics/` |
| Decode | `FrameScheduling/LayerDecoder.cs`, `PreviewWorker.cs`; `VideoAndImageDecoding/VideoDecoderService.cs`, `GpuVideoDecoder.cs`, texture caches |
| Draw | `GpuRendering/DiligentRenderer*.cs` (partial class, 3.2k line core), `RenderThread.cs`, `RenderBackend.cs` -> `SceneRenderer.dll` |

**Flow and threads:** see ARCHITECTURE section 4. Plans are immutable copies; the render thread is the only GPU caller. On Windows, D3D11VA decoder pictures are shared to D3D12 by NT handle (zero copy; D3D11 fallback in `RenderBackend`). On Linux, `RenderBackend` uses Vulkan (`SR_InitVulkan`, `VkAdapterLookup.cpp` device-select layer) and `VideoDecoder_Linux.cpp` decodes via NVDEC -> VAAPI -> CPU into BGRA/NV12/I420. Cascaded directional sun shadow maps (`Native/SceneRenderer/Shadows/ShadowMap.cpp`) work across D3D12, D3D11, and Vulkan without DXR 1.1 (alongside RT shadows in `Shadows/RtFrame.cpp`).

**Effect passes:** a layer's effect chain is split into passes (pass heads start a pass, pointwise effects fuse). The implemented multi-pass design and logging are documented by topic in `docs/renderer-architecture/*.md` (`classification-planner.md`, `multipass-flat-layers.md`, `pass-size-and-pool-budget.md`, `pad.md`, `adjust-iso-depth.md`, `gaussian-blur-pass.md`, `transitions.md`, `async-pipelines.md`, `cache-and-governor.md`, `legacy-removal.md`); chain stress projects: `docs/fx-stress.md`. Read the matching architecture doc instead of reverse engineering `DiligentRenderer.cs`. Debug switches: `SPARKYEDIT_FX_CLASSIFY_ALL`, `SPARKYEDIT_FX_DUMP` (see `generated/envvars.md`); log group `EffectPerformance`.

**Traps**
- Never call renderer functions off the render thread; use `RenderThread.Post/Invoke`.
- Anything read by decode/render threads must be copied into the plan on the UI thread.
- `DiligentRenderer` is split across `*.EffectPerf`, `*.FrameDiag`, `*.PaperDebug`, `*.Readback`, `*.ShadowCost`, `*.EffectDump`: grep all parts.
- `SceneRenderer_shaders/*.hlsl` are dumps, not source.
- A clip's final matrix is its own transform, then `SharedTransformMatrix` (the clip's shared transform at the TIMELINE frame, `SceneBuilder`), then any sequence matrices. Anything that caches or hashes a frame (`PlaybackEngine`, the viewer's redraw signature) must include the group's values, or a group edit with the playhead still will not redraw. The viewer's boxes and pivot cross use the same matrix.

**Verify:** `--scene-test` (no GPU), `--preview-test video.mp4`, `--decoder-test video.mp4` (need media; GPU for the latter two).
