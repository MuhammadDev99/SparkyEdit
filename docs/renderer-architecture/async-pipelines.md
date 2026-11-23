# Renderer architecture: asynchronous pipelines, warm up, and multipass as the default

> **Status: Implemented** — Historical design & verification notes (Stage 8 of the multi-pass effect renderer rewrite, already live in the codebase; kept as architecture reference, not a TODO).

Needs Stages 0 to 7 applied first. **No new `.cpp` file, so no CMake re-configure.**

> Build: `python BuildDlls.py --only renderer`, then rebuild the app (C# changed: `DiligentRenderer.cs`, `DiligentRenderer.EffectPerf.cs`, `VideoSurface.cs`, `CameraViewerWindow.cs`).

## What changed
1. **Multipass is now the default.** `SPARKYEDIT_CHAIN_MODE=legacy` (also `0`, `off`, `no`) goes back to the old renderer. Anything else, or nothing, is multipass.
2. **Async pipelines (viewer only).** A pipeline for a new effect combination is built on Diligent's worker threads (`PSO_CREATE_FLAG_ASYNCHRONOUS` + `SHADER_COMPILE_FLAG_ASYNCHRONOUS`, devices are created with `AsyncShaderCompilation = OPTIONAL`). Until it is READY:
   * a pass that is compiling is **skipped** this frame (the layer is drawn from the picture before it);
   * a layer whose quad has pad room that only the compiling pass fills is **held back** (not drawn) for those frames: drawing it unpadded would stretch it, and the legacy shader would compile on the render thread and is the slow one;
   * adjustment layers / isolated 3D objects whose last pass is compiling are drawn without effects meanwhile;
   * a one-pass layer (legacy whole-chain shader) is drawn plain until ready.
   Never a slower shader, never a blocked frame.
3. **Export waits.** While `SetFinalQuality(true)` the renderer compiles synchronously and `GetStatus(wait)` blocks on anything pending: a final frame always has all its effects.
4. **Redraw when ready.** `SR_PollPipelines` is called after every frame; `DiligentRenderer.PipelinesReady` makes the camera viewer forget its picture signature, so a paused viewer draws again once the effect is ready.
5. **Warm up.** Every registered effect gets its single-effect pipelines built in the background, 2 per frame, at most 4 pending (whole chain of the effect alone; for effects that sample their input also the texture pass and the canvas pass).
6. **Failures keep the culprit logic.** An async FAILED pipeline triggers the same one-effect-at-a-time search (those builds are synchronous on purpose, so the compiler messages reach `SR_GetEffectError`).

## Switches
| Variable | Default | Effect |
|---|---|---|
| `SPARKYEDIT_CHAIN_MODE` | multipass | `legacy` = old renderer |
| `SPARKYEDIT_FX_ASYNC` | on | `0` = compile on the render thread (the old behaviour of Stage 7 pipelines) |
| `SPARKYEDIT_FX_WARMUP` | on | `0` = no start up warm up |

## Log (group EffectPerformance)
```
pipelines: 2 finished, 1 still compiling, 1 layer draw(s) held back until their pad pass was ready
  [Chroma Key] pass into a texture, warm up: 212.0 ms async
  [Glow] last pass onto the canvas: 188.5 ms async
```
A `WARNING ... (RENDER THREAD WAITED)` shows for any `sync` build above 2 ms. The `M` line has a new `compiling=0|1` token, and the layer detail says `compiling:` when it applies. Debug output also has `SceneRenderer: pipeline C key=... ms=... how=...`.

## What to check
| Test | Expected |
|---|---|
| start the app with the effects registered | `SceneRenderer: effect pipelines compile asynchronously (stage 8)`, then `warm up` lines, no `RENDER THREAD WAITED` |
| add a never used combination during playback (Chroma Key + Sharpen + Glow) | no frame hitch above ~2 ms; for a few frames the clip shows without the new effect, then it appears; `compiling=1` on the `M` line |
| same while PAUSED | the picture updates by itself when the pipeline is ready (no scrub needed) |
| Glow (pad) on a clip, first use | clip is absent for a few frames at most (held), never stretched, then appears with its halo |
| export | no `async` lines for the exported frames, `waited`/`sync` only, every effect present |
| `SPARKYEDIT_FX_ASYNC=0` | `how=sync` lines, hitches warned, everything else as Stage 7 |
| `SPARKYEDIT_CHAIN_MODE=legacy` | identical to the legacy renderer |
| an effect with a compile error | the effect is marked failed (`SR_GetEffectError`), the layer draws without it |
| the 4 stress projects | no `legacy=` reasons (Stage 7 state) |

## Assumptions I could not verify (no compiler here)
1. Diligent in `Native/ThirdParties` has `PSO_CREATE_FLAG_ASYNCHRONOUS`, `SHADER_COMPILE_FLAG_ASYNCHRONOUS`, `DeviceFeatures::AsyncShaderCompilation` and `IPipelineState::GetStatus(bool)`. If the build says one is unknown, tell me the exact name your checkout uses.
2. On D3D12 the effect pipelines are created with `AsyncShaderCompilation` enabled only if the device is created by this code (`Lifecycle.cpp`, `D3D12Api.cpp`: done). A device attached from outside (D3D11 shared) may report it disabled: then everything compiles synchronously and the log warns.
3. An async shader compile error surfaces as FAILED status, not in `psOut`; the culprit search rebuilds each effect synchronously to get the messages.
4. `PipelinesReady` is raised on the render thread; the handler only clears a flag.

## Files
Native: `Pipelines/EffectPipeline.cpp`, `Frame/PassExecutor.cpp`, `Frame/InlinePasses.cpp`, `Frame/RenderCanvas.cpp`, `Api/FrameApi.cpp`, `Api/Layers.cpp`, `Api/Lifecycle.cpp`, `Api/D3D12Api.cpp`, `Internal/Types.h`, `Internal/RendererContext.h`, `SceneRenderer.h`.
C#: `PlaybackPipeline/GpuRendering/DiligentRenderer.cs`, `DiligentRenderer.EffectPerf.cs`, `Features/Panels/ViewerPanel/Surface/VideoSurface.cs`, `Features/Panels/ViewerPanel/CameraViewerWindow.cs`.

## Hotfix: async shader compilation on the device is now OPT-IN
The first build crashed at startup (0xC0000005 inside d3dcompiler_47.dll, called from SR_CreateD3D12Shared -> CreatePipeline). The only startup change on that path was Stage 8 asking the device for `AsyncShaderCompilation`.
The device now requests it only when `SPARKYEDIT_FX_ASYNC_DEVICE=1` is set. Default: off, effect pipelines compile on the render thread (the log says so once).
Files: `Api/D3D12Api.cpp`, `Api/Lifecycle.cpp`, `Pipelines/EffectPipeline.cpp` (log text).

## Diagnostics for a crash in SR_EndFrame (0xC0000005)
* `SPARKYEDIT_FX_PASSES=0` switches the pass renderer off (layers with 2+ passes are drawn plain, no pass textures, no inline passes). For bisecting only.
* The crash log's `stage '...'` now names the step: `PassExec: phase 1 / 2 / 3 ...` (phase 3 says draw index, slot, pass count and which texture pass), `InlineChainRun`, or `canvas: flat layer draw N, slot S, K effects`.

## Fix: a paused viewer never redrew when a background pipeline finished
Symptom: after adding an effect (a new combination), the viewer showed NO effects until an effect was toggled. The new pipeline compiles on worker threads and the frame is drawn without it; the "did it finish" check
(`PumpPipelines`) ran only inside a rendered frame, and a paused viewer renders none, so `PipelinesReady` never fired.
Now: `SR_PollPipelines` runs the check itself (`CheckPendingPipelines`), the new `SR_PendingPipelines` says how many are still compiling, and `DiligentRenderer.PollPipelines` polls every 100 ms on the render thread
while any are (no frame needed). Files: `Pipelines/EffectPipeline.cpp`, `Api/FrameApi.cpp`, `Internal/RendererContext.h`, `SceneRenderer.h`, `DiligentRenderer.cs`. No new .cpp: no CMake re-configure.

## Fix: async compilation was still ON although the device was asked for DISABLED
The crash logs of the "hotfix" build still printed `effect pipelines compile asynchronously` and `how=async warm=1` lines: this Diligent build ignores `Features.AsyncShaderCompilation = DISABLED` and starts its worker pool anyway.
The start up warm up then compiled every effect on worker threads while the render thread compiled too -> memory faults inside GraphicsEngineD3D12 / d3dcompiler_47 (before anything was touched, and when an effect was added).
Now `SparkyConfigureAsyncCompile` (Internal/Common.h) also sets `NumAsyncShaderCompilationThreads = 0`, and `AsyncPsoNow` requires SPARKYEDIT_FX_ASYNC_DEVICE=1 whatever the device reports.
