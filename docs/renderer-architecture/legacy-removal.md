# Renderer architecture: delete the legacy path

> **Status: Implemented** — Historical design & verification notes (Stage 10 of the multi-pass effect renderer rewrite, already live in the codebase; kept as architecture reference, not a TODO).

Needs Stages 0 to 9 applied first. **`Frame/ChainPrefix.cpp` is deleted and removed from `Native/SceneRenderer/CMakeLists.txt`, so re-run the CMake configure** (`python BuildDlls.py --only renderer` does it, or delete the renderer's build cache).

> Build: `python BuildDlls.py --only renderer`, then rebuild the app (C# changed: `DiligentRenderer.EffectPerf.cs`, `DiligentRenderer.EffectDump.cs`, `DiligentRenderer.cs` comment only).
> **Delete by hand** (a zip cannot delete): `Native/SceneRenderer/Frame/ChainPrefix.cpp`.

## What is gone
* `SPARKYEDIT_CHAIN_MODE` and `SPARKYEDIT_FX_TRANSITIONS`: there is only the pass renderer now. (Setting them does nothing.)
* `ChainFetchSource`, the `sparky:chain` marker (also removed from `glow.hlsl`), `ShaderEffect::ChainFetch`, the chain prefix pass (`ChainWork`, `ChainSplit`, `ChainOfDraw`, `PrepareChainPrefixes`), the legacy Gaussian Blur path (`PrepareGaussianBlurs`, `BlurAdjustSnapshot`, `BlurResultSrb`), the planner's `FirstStage` / `StageWhy` rollout scaffolding.
* Perf entries `GpuChainPrefix*`, `InfoChainSplit`, `InfoChainFallback`, `InfoFxSlowLayers`, `InfoChainPrefixPixels`, `InfoChainPoolKB`.
* `GetEffectsPso` (whole chain + transition). Effect shaders are now built by ONE function, `GetFusedPso`, through `GetPassPso` (a pass of a plan with 2+ passes) and `GetOnePassPso` (a plan with ONE pass: that pass drawn straight onto the canvas).

## Behaviour: what happens when passes cannot run (always logged, always cheaper, never slower)
| Case | Result |
|---|---|
| ordinary layer, a pass texture could not be made / picture missing | drawn WITHOUT its effects; `M ... state=plain why=<reason>` |
| same, but the quad has room around the picture (pad) | held back (not drawn), same reason (drawn plain it would be stretched) |
| transition does not build as the last pass | drawn through the plain transition without its effects |
| adjustment layer / isolated 3D object, a pass cannot run | does nothing this frame (reason in the `M` line) |
| a pass is still compiling | as Stage 8 (skipped / held), `compiling=1` |

## Log changes (group EffectPerformance)
* `L` line: no `split=` / `pf=`. `mode=` is `MULTI` or `PLAIN`.
* `P` line: no `stage=`, no trailing `why=`.
* `M` line: no `chain=multipass`; `legacy=` is now `why=`; `state=` is `multi | one | plain`. A layer whose effects did not run now always gets its `L`/`P`/`M` lines.
* `C` (compile) lines: key has no leading `0|` (`key=2,5|mp|offscreen`).
* Compact line: no `chain prefix`, `slow chain`, `prefix pass`, `chain textures alive`.

## Effects
The Contract line of every effect header now says `Fetch(uv) = this effect's input picture (the result of the effects before it)`. A few comments that said "original picture" are reworded (Blur, Crop, Sharpen, Edge Detect, RGB Split, Chroma Key). No effect code changed. Registered sources changed, so every effect recompiles once after the update (comments only).

## What to check
| Test | Expected |
|---|---|
| build | compiles; CMake re-configured; no reference to `ChainPrefix` |
| 20 colour effects on a clip | `plan=<ids joined by +>`, `state=one`, same picture as Stage 9 |
| Chroma Key + Sharpen + Glow + RGB Split (stress b) | `mode=MULTI`, no `legacy`/`FALLBACK`/`slow` anywhere, GPU ms = sum of the passes |
| Glow + Motion Blur in a transition, on an adjustment layer, in scene view (stress d) | `state=multi` or `one`, `why=` empty |
| Gaussian Blur anywhere in a chain, in an adjustment layer | blurred at its place, no `legacy` |
| `SPARKYEDIT_CHAIN_MODE=legacy` | ignored, still passes |
| export | full size, identical to Stage 9 output (compare PNG dumps) |
| `SPARKYEDIT_FX_CACHE`, governor, async compile | as Stage 8/9 |

## Assumptions I could not verify (no compiler here)
1. Only the pure CPU part was compiled: `Dev/ChainPlannerTest.cpp` + `ChainPlanner.cpp` build with g++ and all checks pass. The renderer files were edited by search/replace with exact-match assertions, and I grepped for every removed identifier; expect a few compile errors on the first build and send them to me.
2. The C# perf parser now expects the new `M`/`P`/`L` formats above (`why=` on `M`).
3. `#ifdef SPARKY_MULTIPASS` in `EffectLibrary.WithStrength` is kept on purpose: a one-pass layer without room still uses the plain shader.

## Files
Native: `Pipelines/EffectPipeline.cpp`, `Pipelines/TransitionPipeline.cpp`, `Frame/PassExecutor.cpp`, `Frame/InlinePasses.cpp`, `Frame/RenderCanvas.cpp`, `Frame/GaussianBlur.cpp`, `Frame/ChainPlanner.{h,cpp}`, `Api/Layers.cpp`, `Diagnostics/GpuTiming.cpp`, `Internal/Types.h`, `Internal/RendererContext.h`, `Shaders/LayerShaders.h`, `ShadowPerf.h`, `SceneRenderer.h`, `CMakeLists.txt`. Deleted: `Frame/ChainPrefix.cpp`.
C#: `PlaybackPipeline/GpuRendering/DiligentRenderer.EffectPerf.cs`, `DiligentRenderer.EffectDump.cs`, `DiligentRenderer.cs`.
Effects: every `Effects/**/*.hlsl` header (43 files), `glow.hlsl` (marker removed).
Dev: `Dev/ChainPlannerTest.cpp`.
