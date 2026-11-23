# Renderer architecture: static result cache + preview governor

> **Status: Implemented** — Historical design & verification notes (Stage 9 of the multi-pass effect renderer rewrite, already live in the codebase; kept as architecture reference, not a TODO).

Needs Stages 0 to 8 applied first. **No new `.cpp` file, so no CMake re-configure.**

> Build: `python BuildDlls.py --only renderer`, then rebuild the app (C# changed: `DiligentRenderer.EffectPerf.cs`, log text only).

## 1. Static result cache
What the passes BEFORE the last one of a layer made (the texture the last pass reads) is kept between frames while nothing it depends on changes. A still image, a paused clip, a text that does not move, or a layer whose animation only touches its last pass then runs **zero texture passes**.

The key: the picture's identity, its layout, the pass size and room, alpha mode, aspect; per effect of those passes its id, parameters, mask header, whether it made it into its pipeline; the pipeline pointers; an epoch that moves whenever an effect source is registered again; and the time, **only** when one of those effects is animated.

Picture identity: D3D12 decoder picture = wrapper + fence value; D3D12 still image = wrapper; `SR_AddLayerReuse` = the slot's last upload (`SR_AddLayer` always makes a new one); text = a hash of its vertices, shadow key and glyph atlas version. A D3D11 zero copy texture is rewritten in place by the decoder, so it has no identity and is never kept (the log says so).

Never kept (named in the log): export; a Gaussian Blur node among the texture passes; a pass still compiling or skipped; unknown picture identity; a slot drawn twice in one render. One kept texture per slot; unused entries are released after 180 renders; when the pool budget is short, idle entries go first.

## 2. Governor (preview only)
Smoothed effect GPU time (multi pass textures + effect layers + legacy prefix, read from the GPU timestamps a few frames late) over `SPARKYEDIT_FX_BUDGET_MS` for 30 measured frames lowers the pass resolution one step: x1.0 -> x0.75 -> x0.5 of the `SPARKYEDIT_FX_QUALITY` size (never below 0.25). A step comes back after 120 frames in which the bigger size is predicted to fit (cost follows area, 80% of budget). Export frames are never counted and never changed. Adjustment layers and isolated objects follow it too.

## Switches
| Variable | Default | Effect |
|---|---|---|
| `SPARKYEDIT_FX_CACHE` | on | `still` = no decoder pictures, `off` = nothing kept |
| `SPARKYEDIT_FX_GOVERNOR` | on | `0` = off |
| `SPARKYEDIT_FX_BUDGET_MS` | 8 | 1 .. 100 |

## Log (group EffectPerformance)
```
... | cache: 1.0 hit(s), 0.0 miss(es), 2.0 texture pass(es) saved, 31.6 MB kept | governor: pass resolution lowered to x0.75 (preview only, ...)
      cache: HIT, the passes before the last one were not run (2 texture pass(es) saved this frame)
      cache: not kept: a Gaussian Blur node is among the texture passes ...
governor: pass resolution x0.75 (step 1): effects took 11.2 ms of the 8.0 ms budget (over budget, one step down)
```
Native layer report line: `K draw=3 cache=hit|miss|none saved=2 why=...`; governor: `G level=1 scale=0.75 ms=11.2 budget=8.0 why=effects_over_budget|headroom`.

## What to check
| Test | Expected |
|---|---|
| a still image with Chroma Key + Sharpen + Glow | frame 1 `miss`, then `hit`, `texture pass(es)` 0 in the compact line, GPU ms for the layer drops to the last pass only |
| same, change a slider | one `miss`, then `hit` again |
| paused video clip (D3D12) | `hit` while paused; scrub = `miss` per new picture |
| an animated effect (uses `e.time`) in the FIRST passes | `miss` every frame while playing, `hit` when paused |
| animated effect only in the LAST pass (e.g. Glow at the end) | `hit` while playing |
| a Gaussian Blur in the chain | `cache: not kept: a Gaussian Blur node ...` |
| first use of a new combination | not kept while compiling, kept once ready |
| export | no `hit`/`miss` for exported frames; identical output to `SPARKYEDIT_FX_CACHE=off` (compare PNG dumps) |
| `SPARKYEDIT_FX_CACHE=off` | identical to Stage 8 |
| 4 heavy 4K layers, `SPARKYEDIT_FX_BUDGET_MS=3` | a `governor` line after ~1 s, pass size drops; remove layers: steps back after ~2 s |
| pool budget small (`SPARKYEDIT_FX_POOL_MB=256`) with many still layers | kept results of unused slots are freed first, no crash |

## Assumptions I could not verify (no compiler here)
1. `GpuMpPasses`, `GpuFlatFx`, `GpuChainPrefix` are the right phases for "effect GPU time" and are summed in `GpuPoll` through the parent climb.
2. The decoder's `FenceValue` grows with every new D3D12 picture (it is the producer fence the queue waits for). If a paused clip shows `miss` every frame in D3D12, tell me and I'll key on `Pts` too.
3. `SR_AddLayerReuse` callers only reuse when pixels are unchanged.
4. `TextVertex` has no padding that varies (hashed as raw bytes); worst case the text is simply never a hit.
5. `FxMask::test`, `kMaskPoolPoints`, `DrawCmd::FxMasks` are used exactly as in the Stage 8 code.

## Files
Native: `Frame/PassExecutor.cpp`, `Frame/InlinePasses.cpp`, `Frame/RenderCanvas.cpp`, `Diagnostics/GpuTiming.cpp`, `Api/Layers.cpp`, `Internal/Types.h`, `Internal/RendererContext.h`, `ShadowPerf.h`.
C#: `PlaybackPipeline/GpuRendering/DiligentRenderer.EffectPerf.cs`.
Not done (optional in the plan): `RenderStateCache` on disk.
