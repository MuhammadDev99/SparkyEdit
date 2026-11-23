# Renderer architecture: transitions (effects first, the transition last)

> **Status: Implemented** — Historical design & verification notes (Stage 7 of the multi-pass effect renderer rewrite, already live in the codebase; kept as architecture reference, not a TODO).

Needs Stages 0 to 6 applied first. **No new `.cpp` file, so no CMake re-configure.** One shader header changed (`Shaders/LayerShaders.h`): rebuild the renderer.

> Build: `python BuildDlls.py --only renderer`, then rebuild the app (the C# change is log text only).

**Nothing changes unless `SPARKYEDIT_CHAIN_MODE=multipass`.** In legacy mode every transition, effect and log line is exactly what Stage 6 did (the `P` plan line now ends with `|T` for a layer in a transition, it is only a log).

## Decision 2 of the plan (look change), please confirm
I took "next stage" as your OK for plan decision 2 (section 6): **effects now run BEFORE the transition** (legacy: transition, then effects). It is only active in multipass mode. If you do not want it yet:

`SPARKYEDIT_FX_TRANSITIONS=legacy` (with `SPARKYEDIT_CHAIN_MODE=multipass`) keeps every layer of a transition on the legacy path, with the reason `legacy=transitions are left to the legacy path (SPARKYEDIT_FX_TRANSITIONS=legacy)`. Default = passes.

## What it does
* The planner ends the plan of a layer that is inside a shader transition with a **transition pass** (`T`). Every effect pass writes a texture (a one-effect chain is now 1 texture pass + the transition), the transition is the pass drawn onto the canvas.
* The transition keeps its math: `t.screen`, `t.toUv` (screen derivatives) and `t.cover` come from the canvas pixel of the final draw, exactly as before. Only its `Fetch()` changed: it reads **what the effects made of the picture** (padded picture space, un-premultiplied) instead of the layer's own picture. `t.uv` is in picture units, so a layer with room (Glow, Motion Blur) shows its halo through the transition.
* New pipeline `GetTransitionMpPso(effect)` (`Pipelines/TransitionPipeline.cpp`), built on first use, cached per transition, rebuilt when the transition's source is registered again. Same canvas pipeline state as the plain transition (MSAA, scissor, blending).
* A layer **without usable effects** in a transition is not touched (the usual transition code draws it). Adjustment layers and isolated 3D objects never had transitions. Depth tested pictures (3D scene / scene view) are drawn plain as before.
* Legacy fallbacks, each named in the log: the transition does not build as a pass (`legacy=the transition could not be built as the last pass (...)`: the legacy code still draws the transition), or `the texture in front of the transition does not cover the room the layer's pad effects need` (rare: only when every pad pass failed).

## What to check (group EffectPerformance, `SPARKYEDIT_CHAIN_MODE=multipass`)
```
P draw=2 passes=3 tex=2 ... plan=2|5|T why=pad (4), transition (7)
M draw=2 chain=multipass state=multi passes=3 ran=2 ... padx=... legacy=
      passes: 3 | P0 [Chroma Key] -> texture ... | P1 [Glow] -> texture ... | P2 [Transition (after the effects)] -> canvas, 0.xx ms | ...
```

| Test | Expected |
|---|---|
| a clip with ONE colour effect (Vignette) in a Cross Dissolve / Wipe | `plan=<id>|T`, `state=multi passes=2 ran=1`. The vignette is cut by the wipe edge together with the picture |
| Chroma Key -> Glow clip in a transition | `plan=2|5|T`, `padx > 0`, the keyed picture AND its halo go through the transition, nothing is clipped at the quad edge |
| a clip smaller than the canvas / moved, in a wipe | both clips are cut by the same screen edge (`t.screen`), as in legacy |
| a Gaussian Blur in a transition | `plan=B7|T`, the clip IS blurred (now by the node, no more `legacy=not in stage 7 yet`) |
| a clip with effects whose transition has a compile error | `legacy=the transition could not be built as the last pass`, the layer still shows a transition (legacy path) |
| a clip in a transition with NO effect | no `M` line, drawn as before |
| text layer with an effect inside a transition | `state=multi` |
| a clip in a 3D scene / scene view | unchanged: drawn plain |
| 4K clip, small preview | pass size near the on-screen size (Stage 3), the transition pass is one canvas draw |
| export | pass size = the picture's own size |
| `SPARKYEDIT_FX_TRANSITIONS=legacy` | every transition layer says `legacy=transitions are left to the legacy path ...` and looks like Stage 6 |
| anything in legacy mode | identical to Stage 6 |

Stress project (d) (Glow + Motion Blur inside a transition, adjustment layer, scene view) should now show **no `legacy=`** line at all.

## Look changes to know about
* **Order:** `Vignette` in a wipe used to be applied to the wiped picture (the vignette stayed on screen, it followed the wipe edge only through alpha); now the vignette is part of the clip and the wipe cuts the clip with its vignette.
* Transitions that sample the picture at other places (displace, RGB split, blur) now sample the **effect-processed** picture.

## Assumptions I could not verify (no compiler here)
1. `PSIn j = i; j.UV = ...; MakeTransitionInput(j);` compiles in HLSL (copy of the pixel input struct) and the derivatives of `j.UV` give the right `toUv` (they are linear in `i.UV`).
2. `kPSTransitionMpFetch` after the renamed head `Fetch` and before the transition's source: a transition source never defines `Fetch` or `SparkyFetchTex` itself (none in `Transitions/` does; check the build log if one fails: the reason names it).
3. The `Constants` / `g_TexA` layout of the pool SRB fits the new pipeline (same layout as the effect pass pipelines).
4. `BuildLayerPso` variant 1 draws into the canvas exactly like the plain transition pipeline (same description).

## Files
Native: `Frame/ChainPlanner.{h,cpp}` (transition pass `T`), `Frame/PassExecutor.cpp` (gate, transition pass pipeline, room check, `SPARKYEDIT_FX_TRANSITIONS`), `Frame/RenderCanvas.cpp` (the draw), `Pipelines/TransitionPipeline.cpp` (`GetTransitionMpPso`), `Shaders/LayerShaders.h` (`kPSTransitionMpFetch`, `kPSTransitionMpMain`), `Api/Layers.cpp` (reset on re-register), `Internal/Types.h`, `Internal/RendererContext.h`.
C#: `PlaybackPipeline/GpuRendering/DiligentRenderer.EffectPerf.cs` (log text only). Dev: `Dev/ChainPlannerTest.cpp` (12 new checks, passes).
