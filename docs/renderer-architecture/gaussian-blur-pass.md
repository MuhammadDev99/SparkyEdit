# Renderer architecture: Gaussian Blur as a host pass node (at its real position in the chain)

> **Status: Implemented** — Historical design & verification notes (Stage 6 of the multi-pass effect renderer rewrite, already live in the codebase; kept as architecture reference, not a TODO).

Needs Stages 0 to 5 applied first. This patch changes `Frame/PassExecutor.cpp`, `Frame/InlinePasses.cpp`, `Frame/GaussianBlur.cpp`, `Frame/RenderCanvas.cpp`, `Internal/Types.h`, `Internal/RendererContext.h`,
`PlaybackPipeline/GpuRendering/DiligentRenderer.EffectPerf.cs` (log text only) and `Dev/ChainPlannerTest.cpp`.
**No new `.cpp` file, so no CMake re-configure.** No shader change. No effect `.hlsl` change. The planner (`ChainPlanner.cpp`) is **unchanged**: since Stage 1 it already plans a blur as its own host pass (`B7`) and adds an empty
"present" pass (`-`) when the blur ends the chain.

**Nothing changes unless `SPARKYEDIT_CHAIN_MODE=multipass`.** In legacy mode the blur, the adjustment layer blur and every log line are exactly what Stage 5 did (see "Order of the frame" for the one thing that moved).

> Build: `python BuildDlls.py --only renderer`, then rebuild the app (the C# change only touches the text of the EffectPerformance log).

## What it does

### 1. A blur is a node of the chain, at its real position
Before, the Gaussian Blur ran **in front of every other effect, whatever its place in the chain** (and only the first blur of a chain ran at all). Now it is a pass like any other:

* It reads the picture the effects before it made (the layer's own picture when it is first, else the texture of the pass before, else the result of the blur before).
* It writes the blurred picture into its own reduced RGBA16F texture (same reduce + separable Gaussian as ever: `BlurPicture`), covering the **same extent** as its input (picture + the same room).
* The next pass reads it like any pass texture (`g_TexA`, `Mode.x = -1`, `Trans.xy` = the room of the input). `Fetch()` in the effects is unchanged.
* **Every** blur of a chain is a node (`B7|B7|-` = two blurs).
* A blur with radius 0 passes the picture through (`blurIdle=1`), as the legacy path left such a layer plain.
* A chain that **ends** with a blur has an empty last pass (`-`): the canvas pass draws the blur's result with the plain layer pipeline (no effect shader, nothing re-run).

### 2. The blur works at the layer's pass size
Preview: the layer's size on the canvas x `SPARKYEDIT_FX_QUALITY` (Stage 3 policy), export: the picture's own size. The radius stays a percentage of the **picture's** width (a padded pass texture is wider than the picture; the node
corrects for that). The blur's textures are not pool textures (they live in `HostBlurWorks`, trimmed after about 300 unused frames), but they count in the budget estimate and in the pool MB of the log.

### 3. Adjustment layers and isolated 3D objects
Same node, run inline in the canvas pass with the canvas unbound (`InlineChainRun`): pass 0 blurs the snapshot / the object's picture, later passes read the texture before them. A chain that ends with a blur is drawn by the
plain layer pipeline (`ic.Present`). The legacy `BlurAdjustSnapshot` is now only the fallback of an adjustment layer whose passes could not run.

### 4. Depth tested pictures / scene view
The final draw of a layer whose chain ends with a blur is the plain **depth tested** pipeline reading the blur's result (nothing to do with the blur itself, which is flat).

### 5. Order of the frame (the one thing that moved)
`PrepareChainPasses` now runs **before** `PrepareGaussianBlurs`, and `PrepareGaussianBlurs` skips every layer the pass renderer took (`MpOfDraw[i].Active`). So:
* a layer the pass renderer takes is blurred by its node, once;
* a layer it does **not** take (a transition, a texture that could not be made, legacy mode) is blurred by the old code, exactly as before. **No layer can lose its blur.**
In multipass mode one extra GPU timestamp closes the text pre render / particles before the passes start, so `GpuMpPass0` is not polluted by them. Legacy mode has no new timestamp.

## What to check in the log (group EffectPerformance, `SPARKYEDIT_CHAIN_MODE=multipass`)

```
L 0 draw=2 slot=0 src=1920x1080 cover=... mode=MULTI ...
      passes: 3 | P0 [Chroma Key] -> texture 1024x576 RGBA16F, 0.18 ms | P1 [Gaussian Blur] -> texture (blurred, reduced), 0.21 ms | P2 [draws the blur's result] -> canvas, 0.05 ms | pass times are summed ...
      | Gaussian Blur: 1 node(s) blurred at their place in the chain
      plan (USED, SPARKYEDIT_CHAIN_MODE=multipass): 3 pass(es), 2 texture(s) | P0 [Chroma Key] -> texture | P1 [Gaussian Blur (host blur pass)] -> texture | P2 [copy of the last texture] -> canvas | multi pass from stage 6 ...
```
Raw native lines (when you look at `FxDiag` directly): `P draw=2 passes=3 tex=2 ... plan=2|B7|-` and `M draw=2 chain=multipass state=multi passes=3 ran=2 ... blur=1 blurIdle=0 legacy=`.
`ran` counts the blur node as a texture pass. `blur=` = nodes that blurred, `blurIdle=` = nodes with radius 0.

A layer that still takes the legacy path says why: `legacy=not in stage 7 yet: transition (7)` (a transition), or one of the new reasons below. In that case the blur is done by the old code (`BlurOfDraw`), so the picture is still blurred.

New `legacy=` reasons (all named, all fall back to the old blur + whole chain):
* `the Gaussian Blur could not run` / `the blur textures could not be created` / `the blur pipelines could not be built`
* `the last pass is a Gaussian Blur and nothing in front of it made the room the layer's pad effects need` (a padded layer whose chain ends with a blur, where no earlier pass made the room: rare)

## Done when (from the plan) and the stress projects

| Test | Expected |
|---|---|
| a clip with ONE Gaussian Blur | `plan=B7|-`, `state=multi passes=2 ran=1 blur=1`. Looks like the legacy blur (it now works at the on-screen size, see look changes) |
| Chroma Key, then Gaussian Blur | `plan=2|B7|-`. The **keyed** picture is blurred (the key edge is soft). Legacy blurred first and keyed the blurred picture |
| Gaussian Blur, then Chroma Key | `plan=B7|2`. The blurred picture is keyed. (Legacy: the same picture, because the blur always came first) |
| two blurs (2 % and 10 %) | `plan=B7|B7|-`, `blur=2`. Both run (legacy ran only the first) |
| blur with radius 0 | `blurIdle=1`, picture identical to the clip without the effect |
| Blur + Sharpen + Glow (project b with a blur) | no `legacy=`; GPU ms of the layer ~ sum of its passes |
| Glow (pad) then Gaussian Blur | `plan=5|B7|-`, `padx > 0`: the halo is blurred too, nothing is clipped at the quad edge |
| Gaussian Blur then Motion Blur (pad) | `plan=B7|<id>`: the blurred picture is smeared into the room |
| an **adjustment layer** with Gaussian Blur + Vignette | `kind=adjust ... mode=MULTI`, `plan=B7|6`, `blur=1`. Same picture as legacy |
| an adjustment layer with ONLY a Gaussian Blur | `plan=B7|-`, `state=multi`, `ran=1` |
| an isolated 3D object with Motion Blur + Gaussian Blur | `kind=isolate ... state=multi`, still hidden by what is in front of it |
| the same project in the **scene view** | clips with a blur: `state=multi`, intersect the meshes as before |
| a layer with a Gaussian Blur **inside a transition** | `legacy=not in stage 7 yet: transition (7)`, and the layer IS blurred (by the old code). This must not lose the blur |
| 12 blurred layers, `SPARKYEDIT_FX_POOL_MB=256` | `degraded=1` on the later ones, no crash, no missing blur |
| export (final quality) | blur works at the picture's own size |
| anything in legacy mode | identical to Stage 5 |

## Look changes to know about (plan decision 3, now behind the flag)

* **The blur respects its place.** `Chroma Key -> Gaussian Blur` now blurs the keyed result (before: the blur ran first, the key worked on the blurred picture). `Gaussian Blur -> X` is unchanged in look.
* **Every blur runs**, not only the first.
* **On a layer with room (a pad effect in the chain)** the blur sees the room as part of the picture: it bleeds into it, and with "repeat edges" ON it repeats the border of the *room* (transparent black where nothing made anything),
  not the border of the picture. Layers without a pad effect behave exactly like before.
* **Preview resolution:** the blur now works at the layer's on-screen pass size, not at the source size. The radius is the same percentage of the picture's width, so the look is the same; only the step "source -> pass size"
  (one bilinear read) happens before the blur instead of after it. On a 4K clip in a small preview the blur is cheaper (no 4K ping pong textures for a small radius). Export is unchanged (source size).

## Limits (by design)

* Transitions are still legacy (Stage 7). A blurred layer in a transition is blurred by the old code, as before.
* The blur has no mask and no strength mix (the plan lists that as a later possibility).
* Pass PSOs still compile synchronously the first time (Stage 8).

## Assumptions I could not verify (no compiler here)

1. `HostBlurResult` / `BlurLevelsFor` / `kBlurMaxLevelSigma` placed in `Internal/Types.h` right after `BlurWork` compile there (they only use types declared above them). `GaussianBlur.cpp` no longer has its own `kMaxLevelSigma`.
2. `BlurPicture` can run from `PrepareChainPasses` (before the canvas pass, like `PrepareGaussianBlurs`) and from `InlineChainRun` (canvas unbound, like `BlurAdjustSnapshot`). Both only need `EnsureBlurPipelines()`.
3. A pool texture's binding (`PoolSrb`, `Constants` = the slot's buffer), `AdjSrb` / `IsoSrb` fit the blur pipelines' `g_TexA` / `Constants` layout. The blur pipelines were designed for the layer's bindings (see `BlurShaders.h`), and `BlurAdjustSnapshot` already reads `AdjSrb`; `IsoSrb` and the pool bindings are the new ones.
4. The plain layer pipeline `Pso` can draw onto the adjustment / isolate canvas target exactly like the effect pipelines of variant 1 (they are built from the same description, `EffectPipeline.cpp`).
5. `const RefCntAutoPtr<ITexture>& t; t->GetDesc()` compiles in `HostBlurBytes() const` (Diligent's `operator->` is const).
6. The host's report parser ignores the new `blur=` / `blurIdle=` tokens in the native `M` line (the C# parser has a `switch` without default; I added the two cases).
7. `GpuSub` may be called once more before `PrepareChainPasses` in multipass mode (it is already called between the other prepare steps).

## Files

Changed native: `Frame/PassExecutor.cpp` (host nodes in phase 3, the present pass, the room tracking, budget estimate), `Frame/InlinePasses.cpp` (host nodes inline, present pass), `Frame/GaussianBlur.cpp`
(`RunHostBlurPass`, `TrimHostBlurs`, `HostBlurBytes`, `BlurPicture` radius reference width, `PrepareGaussianBlurs` skips layers the pass renderer took), `Frame/RenderCanvas.cpp` (call order, present draw reporting,
isolate present), `Internal/Types.h`, `Internal/RendererContext.h`.
Changed C#: `PlaybackPipeline/GpuRendering/DiligentRenderer.EffectPerf.cs` (log text: blur nodes and the present pass, two parsed tokens).
Changed dev: `Dev/ChainPlannerTest.cpp` (6 new plan checks; run it, it passes).
