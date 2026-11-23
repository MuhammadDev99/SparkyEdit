# Renderer architecture: adjustment layers, isolated 3D objects, scene view / depth tested pictures as passes

> **Status: Implemented** — Historical design & verification notes (Stage 5 of the multi-pass effect renderer rewrite, already live in the codebase; kept as architecture reference, not a TODO).

Needs Stages 0 to 4 applied first. This patch changes `Frame/RenderCanvas.cpp`, `Frame/PassExecutor.cpp`, `Frame/ChainPlanner.{h,cpp}`, `Internal/Types.h`, `Internal/RendererContext.h`, **adds `Frame/InlinePasses.cpp`** and lists it in `Native/SceneRenderer/CMakeLists.txt`.
No C# change. No shader change. No effect `.hlsl` change.

**Nothing changes unless `SPARKYEDIT_CHAIN_MODE=multipass`.** In legacy mode the adjustment layer and isolated object code takes the same path as before (same pipelines, same constants, no new log lines, no new GPU timing marks).

> Because a new `.cpp` file is added, re-run the CMake configure (`python BuildDlls.py --only renderer` does it, or delete the renderer's build cache) before building.

## What it does

### 1. Adjustment layers (source = snapshot of the canvas) run as passes
The snapshot only exists when the canvas pass reaches the layer, so the layer's texture passes cannot be drawn before the canvas pass like those of an ordinary layer. They are drawn **at that moment**, right after the snapshot copy, while the canvas is unbound (the snapshot copy already needs that):

* pass 0 reads the snapshot (`AdjSrb`, plain BGRA, alpha 1), every later pass reads the texture of the pass before (premultiplied, `Mode.x = -1`);
* the passes before the last one write canvas sized pool textures (preview: canvas x `SPARKYEDIT_FX_QUALITY`, rounded up to 64, at most 4096; export: the canvas' own size);
* the canvas is bound again and the **last pass** is drawn over it with the layer's opacity, exactly where the old single shader was drawn;
* the texture the last pass read goes back to the pool at once.
There is no room around the picture here (the scene builder gives adjustment layers no pad), so every pass is canvas sized and its uv is the canvas' uv.

### 2. Isolated 3D objects (source = the isolate target) run as passes
Same thing at the **end marker** of the object: the object has been drawn into its transparent target and resolved (MSAA), pass 0 reads `IsoSrb` (premultiplied), the passes before the last write pool textures, the canvas is bound again, the last pass is blended over it. The object's own opacity is already in its picture (as before).
The check at the **begin marker** ("is there anything to apply, else draw the object plain") now asks for the last pass's pipeline instead of the whole chain's.

### 3. Scene view and pictures of the 3D scene (`d.Depth || ViewActive`)
Flat layers (video, image, text) that are drawn depth tested now go through `PrepareChainPasses` like every other layer:
* the passes before the last one are flat offscreen passes written **before** the canvas pass (nothing to do with depth);
* the **last** pass uses the depth tested pipeline (`GetPassPso(..., variant 2)`, the same one `GetEffectsPso(..., depth=true)` builds for the legacy chain), drawn by the canvas pass with the camera / scene view matrix as before;
* the pass size is taken from the layer's projected size with the scene view's camera (`ViewProj`) or the flat camera, same policy as Stage 3;
* a picture of the 3D scene takes **no** transition (it is drawn plain, as before), so it no longer waits for Stage 7 because of a transition it ignores.
Adjustment layers and isolated objects are not drawn at all in the scene view (as before), so there is nothing to do for them there.

### Shared behaviour
* A plan with **one** pass is still the legacy shader (same picture, nothing to do); the log says `MULTI` / `state=one` for it.
* Gaussian Blur (stage 6) and a chain inside a transition (stage 7) still take the legacy path, with the reason in the log.
* If the last pass cannot be built, or an effect pass texture cannot be created, the layer takes the legacy whole-chain shader, built without the effects that failed, and the log says why.
* The inline passes obey the pool budget: textures other layers hold at that moment count; in preview the pass size is lowered by a quarter until it fits (`degraded=1`, logged); in export nothing is lowered and `InfoMpOverBudget` is raised.
* GPU timing: texture passes are summed into `GpuMpPass0..5` like the ones of ordinary layers; the final draw is filed under `GpuFlatFx0..3` (multipass mode only).

## What to check in the log (group EffectPerformance, `SPARKYEDIT_CHAIN_MODE=multipass`)

Adjustment layers and isolated objects now have their own report lines (before, only flat layers had):

```
L 2 draw=5 slot=-1 src=1920x1080 cover=2073600 mode=MULTI split=0 pf=-1 kind=adjust why= fx=...
P draw=5 passes=3 tex=2 skipped=0 pad=0 stage=5 plan=7|12+3|9
M draw=5 chain=multipass state=multi passes=3 ran=2 skipped=0 size=1920x1088 src=1920x1080 degraded=0 quality=preview padx=0.0000 pady=0.0000 full=1920x1080 legacy=
```
`kind=adjust` or `kind=isolate`. `mode=MULTI` = passes (or a one pass plan). `mode=PLAIN` = the legacy shader. `mode=FALLBACK` (and a `why=`) = the legacy shader that re-runs the effects in front of Glow for every sample, so it is never silent.

Depth tested / scene view layers: `M ... state=multi` where they said `legacy=not in stage 4 yet: scene view / depth tested picture (5)` before.

## Done when (from the plan) and the stress projects

| Test | Expected |
|---|---|
| (d) without the transition: Glow + Motion Blur on an **adjustment layer** | `kind=adjust ... mode=MULTI state=multi`, `ran` = passes - 1, no `legacy=`, Glow sees what the effects before it made; looks like the legacy picture for chains without a spatial effect behind another |
| an adjustment layer with ONE colour effect | `state=one`, identical to legacy |
| a cube / model with Motion Blur (isolated 3D object) + Sharpen | `kind=isolate ... state=multi`; the object is hidden by what is in front of it as before (depth buffer untouched) |
| the same project in the **scene view** | clips with effects: `state=multi` (depth tested last pass), intersect the meshes as before. Adjustment layers / isolated objects: not drawn, as before |
| a clip of the 3D scene (depth tested picture) with Chroma Key + Sharpen + Glow | `state=multi`, picture intersects the 3D objects exactly as without effects |
| a text layer with effects in the 3D scene | same |
| 12 adjustment layers with 3 passes each, `SPARKYEDIT_FX_POOL_MB=256` | `degraded=1` on the later ones, no crash, no missing effect |
| anything in legacy mode | identical to Stage 4 (no new log lines) |

## Look changes to know about

* Adjustment layers and isolated objects: a spatial effect (Sharpen, Glow, RGB Split ...) behind another effect now sees what the effects before it made (decision 1 of the plan, now also here). Before, it saw the unprocessed snapshot / object.
* In preview the adjustment layer's intermediate passes run at canvas size x quality, rounded up to 64. At quality 1 that is the canvas (plus up to 63 px, which only stretches the sampling by less than a pixel).
* Transparent-black rim: none. Passes cover exactly the canvas, there is no room.

## Limits (by design)

* Gaussian Blur (6) and transitions (7) are still legacy. An adjustment layer with a Gaussian Blur uses `BlurAdjustSnapshot` exactly as before.
* A depth tested layer's pass size uses its projected size from the camera of this frame; a layer very close to the camera (or behind it) uses the capped picture size (`<= 4096`), as in Stage 3.
* Pass PSOs still compile synchronously the first time (Stage 8). An adjustment layer's first frame with a new combination can hitch.
* If the multipass path fails for an isolated object at the **end** marker (a pass texture cannot be created) and the legacy chain then has no usable effect either, the object is not drawn that frame (it was already redirected into its own target at the begin marker). Only reachable when texture creation fails.

## Assumptions I could not verify (no compiler here)

1. `GpuSub(...)` may be called from inside the adjustment / isolate branches (they are inside the colour pass like the flat layers).
2. `AdjCb` / `IsoCb` are `Consts` sized buffers (the old code maps them as `Consts`); the pass textures' bindings (`PoolSrbCb`) bind the same buffer as `Constants`, one binding per buffer.
3. The DrawCmd of an isolate **end marker** carries `FxIds / FxParams / FxMasks / FxTime / FxAspect` (the old code read exactly those from it).
4. `ViewProj` (the scene view camera) can be used with `Mul(d.Model, ViewProj)` to project the quad's corners (the canvas pass does `Mul(d.Model, viewProj)` with `viewProj = ViewProj`).
5. The host's report parser ignores the new `kind=` token and accepts `slot=-1` (it parses `key=value` tokens with a switch on the key).

## Files

Added native: `Frame/InlinePasses.cpp` (+ one line in `Native/SceneRenderer/CMakeLists.txt`).
Changed native: `Frame/RenderCanvas.cpp` (adjustment layer branch, isolate begin / end markers), `Frame/PassExecutor.cpp` (depth tested layers, `PoolSrbCb`), `Frame/ChainPlanner.{h,cpp}` (`StageReasonsAbove`), `Internal/Types.h` (`InlineChain`, `MpDraw::Depth`), `Internal/RendererContext.h` (declarations).
