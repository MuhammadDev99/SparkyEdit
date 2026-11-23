# Renderer architecture: pad (Glow, Motion Blur, Auto Motion Blur) as passes

> **Status: Implemented** — Historical design & verification notes (Stage 4 of the multi-pass effect renderer rewrite, already live in the codebase; kept as architecture reference, not a TODO).

Needs Stages 0, 1, 2 and 3 applied first. This patch edits `PassExecutor.cpp`, `RenderCanvas.cpp`, `EffectPipeline.cpp`, `LayerShaders.h`, `Types.h`, `RendererContext.h`, `ShadowPerf.h`,
`DiligentRenderer.EffectPerf.cs` on top of them, and four C# files that are NOT part of the native build: `EffectLibrary.cs`, `MotionBlurMotion.cs`, `AutoMotionBlur.cs`, `EffectReach.cs`.

**Nothing changes unless `SPARKYEDIT_CHAIN_MODE=multipass`**, with one exception you must know about (decision 4 below: the summed room also makes the quad a little bigger in legacy mode).

> **Build BOTH sides together.** `python BuildDlls.py --only renderer` **and** the normal C# build. The C# pad wrapper and the native shader depend on each other:
> new C# + old DLL = fine (legacy behaviour, the new `#ifdef` is simply false). New DLL + old C# = the pad effects map their uv twice and Glow looks wrong.

## What it does

A layer with a pad effect (Glow, Motion Blur, Auto Motion Blur: the three that carry `sparky:pad`) used to stay on the legacy path ("pad (4)"). Now it runs as passes.

**Padded picture space** (plan §2.3):

* The scene builder already draws the layer's quad bigger by the room R (per side, in picture widths / heights) and writes R into floats 7, 8 of every pad effect. The native side reads R from there.
* Every pass texture of the layer, and the quad of the last pass, covers **the picture plus R on each side**. All passes of a layer have the same size, so each pass reads its input 1:1.
* Inside a pass the host turns the pixel into **picture units** (`e.uv`: 0..1 = the picture, outside = the room) and `Fetch(uv)` turns picture units back into the input texture's uv. Outside the input it returns transparent black.
  This happens in the generated shader (`kPSEffectMpFetch`, `kPSEffectStartMultipass` in `LayerShaders.h`), so **every** effect of the pass sees picture units, not only the pad ones.
  Consequence: masks and picture-unit parameters of non-pad effects on a padded layer are now right (in legacy their `e.uv` was in the bigger quad's space).
* Two cbuffer floats that nothing else uses carry R: `g_FxIn.zw` = room of the pass's output, `g_Trans.xy` = room of its input (0 when it reads the layer's own picture, R when it reads a pass texture).
  No cbuffer layout change, so the `static_assert`s are untouched.
* **No room (R = 0) = exactly Stage 2 / 3**: `Fetch` is the plain clamped fetch, the pixel's uv is its own.
* The C# wrapper (`WithStrength`) now has `#ifdef SPARKY_MULTIPASS`: in a pass it does **not** remap `e.uv` and does **not** replace `e.color` by the layer's original picture. That replacement is what threw away every effect in front of a pad effect
  and cut off an earlier Glow's halo. The alpha weighted strength mix is unchanged. Without the define (legacy) the wrapper is byte for byte what it was.
* A padded layer with **one** pass (for example just Glow) is also drawn this way: the pass reads the layer's own picture and draws straight onto the canvas over the padded quad (`state=multi passes=1 ran=0`).
* Pass size policy (Stage 3) now applies to the padded picture: preview = the padded quad's size on the canvas x quality (cap 4096), export = the padded picture's own size (cap 16384). The budget loop ignores layers that hold no texture.
* The shader of a pass is a different shader than the legacy one (own pipeline key `|mp`, as in Stage 2). Culprit detection builds each effect alone in the same space.

### Decision 4 (summed room), implemented
`MotionBlurMotion.Fill`, `AutoMotionBlur.Fill`, `EffectReach.Fill` now **add** the rooms of the effects on a layer (clamped to `EffectReach.MaxPad` = 2.0 in total) instead of taking the largest. With one pad effect nothing changes.
With two (Glow + Motion Blur) the quad is bigger by the smaller one too. This also happens in legacy mode (the legacy wrapper maps the same room, so the picture stays right, the quad is just bigger). To revert: put `Math.Max` back at the three places marked "Stage 4".

## What to check in the log (group EffectPerformance)

* Compact line, multi pass tail has one new field: `..., 0.0 lowered by the budget, 1.0 with room around the picture (pad effects)`.
* Layer `M` line has `padx=0.0600 pady=0.0600 full=2160x1215` (room per side as a fraction of the picture, and the padded picture's own size). Zero = no room.
* Layer `passes:` line ends with `| room 6.0% x 6.0% per side (the textures cover picture + room)` and the first texture pass says `(picture + room 4070x2290, preview size policy)` when it is smaller than that.
* A layer with a pad effect **no longer** says `legacy: not in stage 2 yet: pad (4)`. Now the legacy reasons you can still see for such layers are 5 (adjustment layer, isolated 3D object, scene view / depth), 6 (Gaussian Blur), 7 (transition).
  The text is `not in stage 4 yet: ...` (it only names the stages above 4).
* New legacy reason: `no pass pipeline of the padded layer could be built` (every pass of a padded layer failed to compile: stretching the picture over the bigger quad would be wrong).

## Done when (from the plan) and the stress projects

| Test | Expected |
|---|---|
| (b) Chroma Key, Sharpen, Glow, RGB Split, 4K | `mode: MULTI`, 4 passes (3 textures + canvas), `padx` > 0, no `SLOW`, `chain textures alive` ~0. Glow sees the **keyed** picture (no green screen glowing) and its halo spills past the picture's edge, not cut at the quad edge. GPU ms <= the legacy baseline you sent for Stage 0. |
| Chroma Key -> Glow (just those two) | the plan's own test: keyed picture + halo kept, 2 passes |
| Glow alone, 1080p | `state=multi passes=1 ran=0`, `padx` > 0. Compare with the legacy PNG: same picture, same halo, edge of the picture as hard as before |
| Motion Blur alone (Direction, 10%) | smear spills out of the picture as before; a still clip with Follow Motion: `padx=0`, then it is the Stage 2 / 3 path |
| (c) 30 mixed effects incl. Glow | no longer `pad (4)`; one pass per sampling effect, ms about the sum of the passes |
| (a) 64 colour effects | unchanged: `state=one`, identical to legacy, no textures |
| (d) transition / adjustment layer / scene view | still legacy with the stage-5/6/7 reason, looks as in the baseline |
| 4K clip with Glow radius 5%, small preview, then export one frame | preview pass size close to the padded quad on screen; export `quality=final`, size = picture + room (e.g. 4224x2376) |

## KNOWN LIMIT: two pad effects in a row do not see each other's spill (needs your decision, "Stage 4b")

The plan's done-when says "Glow -> Motion Blur smears the halo too". **That is not delivered by this patch, on purpose.** Guardrail 4 says effect `.hlsl` files stay unchanged, and the three pad effects are written like this:

* they sample with `Fetch(saturate(q))`, so they never read the room, and
* they cut every tap outside the picture themselves (`s.a *= on ? 1.0 : 0.0` in Motion Blur / Auto Motion Blur, `tap = (room && !on) ? 0.0 : s.a` in Glow).

What you get today, with the host doing everything it can: Chroma Key -> Glow is right (the part that matters). Glow -> Motion Blur: the Motion Blur sees the **glowed picture inside the picture rectangle** (before this patch it saw the original: the glow was lost completely),
but the halo that lies **outside** the picture rectangle is dropped by the Motion Blur. Motion Blur -> Glow: the Glow does not light the smear that spilled into the room.

The fix is small and local: under `#ifdef SPARKY_MULTIPASS`, `Fetch(q)` instead of `Fetch(saturate(q))` and no "tap is outside" cut (in Motion Blur / Auto Motion Blur keep `tw` so a pixel on the picture still ignores taps past its edge; in Glow `tap = s.a`).
It is about 3 lines per file in `motionblur.hlsl`, `automotionblur.hlsl`, `glow.hlsl`, legacy code untouched. **Say yes and I will do it as Stage 4b.** Until then the stage works without it.

## Look changes to know about

* A pad effect now sees the effects before it (Chroma Key -> Glow glows the keyed picture). This is decision 1, now also for pad effects.
* Non-pad effects on a layer that also has a pad effect now work in picture units (their masks sat in the bigger quad's space in legacy). Correct, but a mask on such a layer can move.
* The picture's edge inside a padded layer is a hard edge at the pass texture's resolution (in legacy it was a hard per pixel test on the screen). In preview at quality 1 they are about the same; at `SPARKYEDIT_FX_QUALITY=0.5` it is visibly coarser. Tell me if it bothers you: a soft edge is possible.

## Limits (by design)

* Adjustment layers, isolated 3D objects, scene view / depth tested pictures (5), Gaussian Blur (6), transitions (7) are still legacy. Adjustment layers and 3D objects never get room anyway (`canPad` is false for them in the scene builder).
* The room is the layer's whole room in every pass, even in the passes before the first pad effect (plan §2.3). Costs memory, not quality.
* A room of 2.0 (the C# maximum) on a 4K picture is a 5x5 picture: export clamps it at 16384 px per side and the budget log warns. Normal Glow / Motion Blur rooms are a few percent.
* Pass PSOs still compile synchronously the first time (Stage 8).

## Assumptions I could not verify (no compiler here)

1. The HLSL compiler accepts `#ifdef / #else / #endif` with an empty first branch inside the wrapper's function body, and `#define SPARKY_MULTIPASS 1` in front of the first `cbuffer`. (Standard preprocessor, the effects already use `#define` / `#line`.) I checked the generated text for balanced braces and the one `Fetch` rename; if a pass shader fails to compile the log prints the error and the culprit logic marks the effect, as always.
2. `d.Model` of a padded layer is the padded quad (`RenderScene.DrawModel` = `PadModel ?? Model`, which is what `DiligentRenderer` sends). If a path sends the unpadded `Model` while the effects carry a room, the picture would be drawn too big on the padded texture. The `M` line prints `padx` so you can see it.
3. `g_FxIn.zw` and `g_Trans.xy` are written only by the paths I changed; the legacy canvas draw writes `FxIn[2..3] = 0` and `Trans = 0` for every non transition layer (RenderCanvas.cpp), so a legacy shader that never reads them is unaffected.
4. Floats 7 and 8 of a `sparky:pad` effect are the room for every effect that carries the marker (the existing contract of `WithStrength`).

## Files

Changed native: `Frame/PassExecutor.cpp`, `Frame/RenderCanvas.cpp`, `Pipelines/EffectPipeline.cpp`, `Shaders/LayerShaders.h` (new constants only), `Internal/Types.h` (`MpDraw`), `Internal/RendererContext.h`, `ShadowPerf.h` (`InfoMpPadded`).
Changed C#: `Features/Panels/EffectsPanel/EffectLibrary.cs`, `PlaybackPipeline/SceneComposition/MotionBlurMotion.cs`, `AutoMotionBlur.cs`, `EffectReach.cs`, `PlaybackPipeline/GpuRendering/DiligentRenderer.EffectPerf.cs`.
Effect `.hlsl` files: **unchanged**.
