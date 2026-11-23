# Renderer architecture: pass size policy + pool budget

> **Status: Implemented** — Historical design & verification notes (Stage 3 of the multi-pass effect renderer rewrite, already live in the codebase; kept as architecture reference, not a TODO).

Needs Stages 0, 1 and 2 applied first (this patch edits `PassExecutor.cpp`, `RenderCanvas.cpp`, `Types.h`, `RendererContext.h`, `ShadowPerf.h`, `DiligentRenderer.EffectPerf.cs` on top of them).

**Nothing changes unless `SPARKYEDIT_CHAIN_MODE=multipass`.** Legacy mode is untouched.

## What it does

1. **Pass size follows the layer (preview).** Before, every pass texture had the picture's own size (a 4K clip = 66 MB per texture even when it covers a quarter of the canvas). Now the size is
   `clamp(layer size on the canvas x SPARKYEDIT_FX_QUALITY, 64, min(source, 4096))`, rounded **up to a multiple of 64**, with hysteresis (a texture only gets smaller when the layer shrank by 128 px or more, so an animated zoom does not make a new texture every frame).
   "Layer size on the canvas" = the lengths of the quad's two edges in canvas pixels (rotation does not inflate it). A quad that reaches behind the camera uses the capped picture size.
2. **Export is never reduced.** The export now tells the renderer (`SR_SetFinalQuality(1)` around each exported frame, `VideoSurface.RenderAndRead(..., finalQuality: true)` from `Export.Job.cs`). In that frame the pass size is the **source's own size**, quality 1.
3. **Pool budget** `SPARKYEDIT_FX_POOL_MB` (default 1536). A frame needs: the last texture of every layer (they stay until the canvas pass) + one scratch texture (the biggest layer with 3+ passes).
   * Preview: while that is over budget, the biggest layer's pass size is lowered by a quarter, again and again, until it fits (or everything is at 64). Logged, never silent, no effect is ever dropped.
   * Export: nothing is reduced; if it does not fit, the log warns (`InfoMpOverBudget`).
   * Free textures that do not fit are freed oldest first before a new one is created. Unused textures are still freed after ~300 frames.
4. `SPARKYEDIT_FX_QUALITY` (0.25 .. 1.0, default 1.0): preview only. Stage 9's governor will drive it.

## Build and run

1. `python BuildDlls.py --only renderer`, then the normal C# build (no CMake change in this stage).
2. Set `SPARKYEDIT_CHAIN_MODE=multipass`. Optional: `SPARKYEDIT_FX_QUALITY=0.5`, `SPARKYEDIT_FX_POOL_MB=256` (a small budget is the easy way to see the degrade path).
3. If `SceneRenderer.dll` is older than the C# build, the export just keeps the preview sizes (the entry point `SR_SetFinalQuality` is optional in C#).

## What to check in the log (group EffectPerformance)

* Compact line, multi pass tail is now:
  `| multi pass: 1.0 layer(s) as passes, 3.0 texture pass(es), 6.2 Mpx written, pass pool 31.6 MB of 1536 MB budget, 1.0 layer(s) with passes smaller than their picture, 0.0 lowered by the budget`
* Layer `passes:` line, first texture pass says why it is that size:
  `P0 [Chroma Key] -> texture 1920x1088 RGBA16F (picture 3840x2160, preview size policy), 0.4 ms`
  or `(... LOWERED to fit SPARKYEDIT_FX_POOL_MB)`, or `(final render: the picture's own size)` while exporting.
* `M` line has new fields: `size=<pass> src=<picture> degraded=<0|1> quality=<final|preview>`.
* `WARNING: the effect pass textures do not fit SPARKYEDIT_FX_POOL_MB ...` when nothing more can be reduced (or in export).
* OutputDebugString: `effect pass pool: N layer(s) as passes need X MB of Y MB, K layer(s) with a reduced pass size` (printed when K changes).

## Done when (from the plan)

| Test | Expected |
|---|---|
| (b2) Chroma Key, Sharpen, RGB Split, 4K clip in a 1080p project, preview | pass textures about the layer's size on the canvas (e.g. 1920x1088), `degraded=0`, pass pool far below 3 x 66 MB |
| same project, zoom the layer in/out with the keyframe animation | pass size changes in steps of 64, not every frame (log `size=` stays stable between steps) |
| same project, **export** one frame with `SPARKYEDIT_FX_DUMP` or the export dialog | `quality=final`, size = 3840x2160 |
| 12+ stacked 4K layers with 3+ passes, `SPARKYEDIT_FX_POOL_MB=256` | `degraded=1` on the biggest layers, pool MB <= 256, no missing effect, no crash |
| (a) 64 colour effects | still `state=one`, identical to legacy, no textures |

## Look change to know about

* In preview the pass runs at the layer's size on the canvas, in export at the source's size. For effects with taps measured in pixels (Sharpen, RGB Split, Glow radius in texels...) the result is the same *in picture units* (the effects use picture-unit params) but the preview can look slightly softer than the export on a 4K clip. This is plan point C14. Please look at it on the PNGs: `SPARKYEDIT_FX_QUALITY=1` preview vs export.
* Pass 0 reads the source with bilinear filtering. A 4K -> 1080p reduction is 2:1 (fine); a much bigger reduction (8K clip as a small picture) can alias a little before the effect runs. Mip chains are not in the plan; tell me if you see it.

## Limits (by design)

* Still flat layers only (pad 4, adjustment/3D/scene view 5, Gaussian Blur 6, transitions 7 stay legacy with their named reason).
* Pass PSOs still compile synchronously the first time (Stage 8).
* The degrade loop works per frame, from the layers drawn as passes in that frame; layers that stay legacy (and the old chain prefix textures) are not part of the budget.
* Sizes are per slot; if two layers share a slot index over time, the hysteresis memory is simply reused (harmless).

## Assumptions I could not verify (no compiler here)

1. `kCanvasWorldHeight` (2.0) and `Mul(d.Model, Scale(1/halfW, 1/halfH, 0))` give the same `mvp` the canvas pass builds for a flat layer (`RenderCanvas.cpp` L1055). I tested the projection maths on the CPU (full canvas layer -> 1920x1080, half -> 960x540, rotated -> unchanged, behind the camera -> rejected) with a stand-alone copy of the helper functions.
2. The unit quad corners are (+-0.5, +-0.5) as in `kVS`.
3. `SR_SetFinalQuality` must run on the render thread under the render lock: it does (inside the `RenderThread.Invoke` of `RenderAndRead`).
4. The export path is only `VideoSurface.RenderAndRead` from `Export.Job.cs`. The eyedropper, roto brush and viewer calls keep `finalQuality = false`.

## Files

Changed: `Native/SceneRenderer/Frame/PassExecutor.cpp` (rewritten in 3 phases: plan + size, budget, draw), `Frame/RenderCanvas.cpp` (perf fields, `M` line), `Internal/Types.h`, `Internal/RendererContext.h`, `ShadowPerf.h` (4 new info phases), `SceneRenderer.h`, `Api/SceneSettings.cpp` (`SR_SetFinalQuality`),
`PlaybackPipeline/GpuRendering/DiligentRenderer.cs` (`SetFinalQuality`), `DiligentRenderer.EffectPerf.cs`, `Features/Panels/ViewerPanel/Surface/VideoSurface.cs`, `Features/Windows/ExportWindow/Export.Job.cs`.
Shaders and every effect `.hlsl`: unchanged.
