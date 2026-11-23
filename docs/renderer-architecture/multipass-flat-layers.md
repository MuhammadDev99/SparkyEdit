# Renderer architecture: multi pass for plain flat layers (video, image, text, zero copy)

> **Status: Implemented** — Historical design & verification notes (Stage 2 of the multi-pass effect renderer rewrite, already live in the codebase; kept as architecture reference, not a TODO).

Needs Stage 0 and Stage 1 applied first (this patch edits `RenderCanvas.cpp`, `ChainPrefix.cpp`, `RendererContext.h`, `Types.h`, `ShadowPerf.h`, `EffectPipeline.cpp` and `DiligentRenderer.EffectPerf.cs` on top of them).

**Nothing changes unless you set `SPARKYEDIT_CHAIN_MODE=multipass`.** Without it the renderer behaves exactly as after Stage 1.

## What it does

With `SPARKYEDIT_CHAIN_MODE=multipass`, a flat layer that carries effects is split into passes by the Stage 1 planner
(one pass = an effect that samples its input + the colour effects fused behind it):

* every pass **but the last** is drawn into an RGBA16F texture from a pool, **before** the canvas pass (`PrepareChainPasses`, new file `Frame/PassExecutor.cpp`);
* pass 0 reads the layer's own picture, pass k reads the texture of pass k-1 (`Fetch(uv)` = "this effect's input");
* the **last pass** is drawn by the canvas pass, with the layer's quad and opacity, reading the last texture (`Mode.x = -1`, the same mechanism the old chain prefix used);
* each pass uploads only **its own** effects' parameters and masks;
* the old `sparky:chain` re-run of the effects in front (the 28x Glow cliff) is **switched off** inside passes (`GetPassPso`), so no effect ever runs again for another effect's samples.

A layer is drawn as passes only when its plan is **stage 2** and has **two or more passes**:

| Layer | What happens | Log |
|---|---|---|
| plan has 1 pass (all colour effects, or a sampling effect first) | drawn the usual way: the legacy shader *is* that one pass, so the picture is identical | `state=one`, `mode=MULTI` |
| plan has 2+ passes, plain flat layer | drawn as passes | `state=multi`, `mode=MULTI` |
| pad effect (Motion Blur, Drop Shadow ...) | legacy path (Stage 4) | `legacy=not in stage 2 yet: pad (4)` |
| inside a transition | legacy path (Stage 7) | `... transition (7)` |
| Gaussian Blur in the chain | legacy path (Stage 6) | `... Gaussian Blur (6)` |
| scene view / 3D picture (depth tested) | legacy path (Stage 5) | `... scene view / depth tested picture (5)` |
| adjustment layers, isolated 3D objects | legacy path (Stage 5), no `M` line yet | |

Legacy layers keep everything they had before, including the old chain prefix. A legacy layer is never *slower* than before.

## Build

1. `python BuildDlls.py --only renderer` (CMake now lists `Frame/PassExecutor.cpp`), then the normal C# build.
2. Set `SPARKYEDIT_CHAIN_MODE=multipass` (a `.bat` file or the system settings) for the multi pass run. Leave it unset for the legacy baseline.

Keep the Stage 0 variables (`SPARKYEDIT_FX_DUMP=<folder>` etc.) and `SPARKYEDIT_FX_CLASSIFY_ALL=1` if you like. Use a new dump folder per run, e.g. `stage2-multipass`.

## What to check in the log (group EffectPerformance)

1. Compact line, new tail: `| multi pass: 1.0 layer(s) as passes, 3.0 texture pass(es), 6.2 Mpx written, pass pool 47.5 MB` and a new field `multi pass textures X ms` (the GPU time of all texture passes). Total effect cost = `effect layers` + `multi pass textures`.
2. `EFFECT LAYERS` block, per layer: `mode: MULTI`, and a `passes:` line like

   `4 | P0 [Chroma Key] -> texture 3840x2160 RGBA16F, 0.8 ms | P1 [Sharpen] -> texture 3840x2160 RGBA16F, 0.6 ms | P2 [Glow + Vignette] -> texture ..., 1.1 ms | P3 [RGB Split] -> canvas, 0.5 ms | pass times are summed over all layers drawn as passes in the frame`

   Texture pass times come from new phases `GpuMpPass0..5` (pass 5 = the 6th and every later pass). They are **summed over all layers** drawn as passes in the frame, so they are exact only when one layer is. The last pass is the canvas draw (`GpuFlatFx<n>`).
3. A layer that stays legacy prints `multipass: legacy: <reason>` right under `passes:`, and its `plan` line says `NOT used for this layer`.
4. `chain textures alive` (the old prefix pool) should be ~0 for layers that run as passes; `pass pool ... MB` is the new pool.

## Stress projects (docs/fx-stress.md)

| Project | Expected with `multipass` |
|---|---|
| (a) 64 colour effects, 4K | `state=one`, `mode=MULTI`, `passes: 1`. **Pixel identical** to legacy (same shader, same draw). GPU ms same as baseline. |
| (b) Chroma Key, Sharpen, Glow, RGB Split, 4K | **stays legacy in Stage 2**: Glow is a pad effect (with Motion Blur and Automotion Blur it is one of the 3), so the plan says `pad (4)` and the log says `multipass: legacy: not in stage 2 yet: pad (4)`. It looks and costs exactly as in the baseline. Glow runs as a pass in Stage 4. |
| (b2) **new, for this stage**: Chroma Key, Sharpen, RGB Split, 4K (the same clip, Glow removed) | 3 passes: `P0 [Chroma Key] -> texture`, `P1 [Sharpen] -> texture`, `P2 [RGB Split] -> canvas`. Sharpen and RGB Split now see the keyed picture (check the PNG: no green fringe / no background showing through the sharpening). |
| (c) 30 mixed spatial effects, 1080p | if the chain contains Glow (or Motion Blur / Automotion Blur) the whole layer stays legacy (`pad (4)`). **Also try (c2): the same chain without Glow**: about one pass per sampling effect, colour effects fused into the pass in front of them. |
| (d) Glow + Motion Blur in a transition, adjustment layer, scene view | all legacy with named reasons (4, 5, 7). Nothing should look different from baseline. |

(The planner decides; the `P ... stage=` line of each layer says which stage a layer needs. Send me the blocks where a layer you expected to run as passes says `legacy`.)

## Look change (decision 1 in the plan)

In multipass mode a sampling effect (Sharpen, RGB Split, Emboss ...) sees the effects **before** it, not the original picture. Old projects with e.g. Chroma Key -> Sharpen look different (correct, but different). Compare the PNGs of `baseline` and `stage2-multipass`.

## Limits of Stage 2 (by design)

* Pass textures have the picture's own size (no resolution policy yet: Stage 3). A 4K layer with 3 texture passes holds 2 or 3 textures of 66 MB (scratch textures are reused, the one the canvas draw reads stays until the end of the frame).
* The pool has no memory budget yet (Stage 3). Entries unused for ~300 frames are freed.
* A pass pipeline that is not built yet compiles **synchronously** the first time (a hitch once per new pass combination; Stage 8 makes this asynchronous). Pass pipelines are cached per pass, so a combination of known passes does not recompile.
* If every effect of a pass fails to compile, that pass is skipped (its input goes on unchanged) and the effects are marked failed, as before. `skipped=` in the `M` line counts these.
* If a pool texture cannot be created the layer falls back to the legacy path for that frame (`legacy=an effect pass texture could not be created`).
* Per-pass GPU timestamps share the existing 96-timestamp budget per frame; with very many passes the later ones fold into the next timestamp.

## Assumptions I could not verify (no compiler here)

1. The SRB for a pool texture is made from `Pso` (the plain layer pipeline) and used with every effect pipeline, as `ChainResultSrb` already does. One binding per (texture, constant buffer), at most 16 kept per texture.
2. `SetRenderTargets(..., nullptr depth)` with the offscreen pipeline (no depth, 1 sample, no scissor) behaves as in `PrepareChainPrefixes`; I copied that code path.
3. Every pass maps the slot's constant buffer with `MAP_FLAG_DISCARD` (like the old prefix pass), and the canvas draw maps it again afterwards. That is how it already worked for prefix layers.
4. Extra constant-buffer upload: every texture pass clears and writes the whole `Consts` struct (~25 KB). 64 passes = ~1.6 MB per frame, negligible next to the passes themselves; Stage 8/9 can shrink it.

## Files

New: `Native/SceneRenderer/Frame/PassExecutor.cpp`, `docs/stage2-multipass-flat-layers.md`
Changed: `CMakeLists.txt`, `Internal/Types.h` (PoolTex, MpDraw), `Internal/RendererContext.h` (members, `GetPassPso`, includes the planner header), `Pipelines/EffectPipeline.cpp` (`GetPassPso`, `multipass` flag), `Frame/RenderCanvas.cpp` (calls the executor, draws the last pass, M line, counters), `Frame/ChainPrefix.cpp` (skips layers the executor took), `ShadowPerf.h` (phases `GpuMpPasses`, `GpuMpPass0..5`, `InfoMp*`), `PlaybackPipeline/GpuRendering/DiligentRenderer.EffectPerf.cs` (parses the `M` line, prints MULTI layers).
Shaders (`LayerShaders.h`) and every effect `.hlsl`: **unchanged**.
