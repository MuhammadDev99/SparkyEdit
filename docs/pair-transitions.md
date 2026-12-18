# Pair transitions (VFX Unlock, Stage 03)

A transition runs **once per clip** in the original contract (`"mode": "layer"`, the default): each run sees only its own picture and changes its own alpha. A **pair** transition
(`"mode": "pair"`) runs **once per canvas pixel**, sees both clips and returns the final pixel. Existing `.sptrans` files are untouched.

## Contract
`.sptrans`: `{ "id": "...", "mode": "pair", "shader": "x.hlsl", "params": [ up to 128 ] }`. HLSL defines `float4 Transition(PairInput t)` and may call `FetchFrom(uv)` / `FetchTo(uv)` (canvas uv, straight alpha,
transparent outside the clip) and the whole SparkyStd library. `PairInput`: `uv, aspect, progress, seed, time, duration, hasFrom, hasTo, values, values2, values3, values4` (see `kPSPairDecl` in
`Native/SceneRenderer/Shaders/LayerShaders.h`). Parameters 0..15 map to `values.xyzw, values2.xyzw, values3.xyzw, values4.xyzw`; parameters 16..127 travel in `g_FxPX` via `SR_SetLastDrawTransitionExtras` and are read with `SparkyParam(t, i)` (which works for all `0..127`, and also on `TransitionInput` in layer mode).

`TransitionLibrary.Parse` validates the pair: `"mode"` must be `layer`, `pair`, or `scene`; a pair source has to define `Transition(PairInput ...)`, a layer source must not (comments are ignored when this is checked).
Parameter cap: 128 for all picture modes (4 for audio transitions), `TransitionDefinition.ParamLimit(mode)`. `TransitionSettings` keeps `P0..P3` positional and stores indices 4..127 in a compact canonicalized `_extra` array (null when all zero), so saved projects and every existing
constructor call are unchanged; `Save.Mapper` stores differing values by parameter name (no DTO change).

## Native path
1. C#: `DiligentRenderer.MarkPairTransition` calls `SR_SetLastDrawPairTransition(r, effect, role, pairId, progress, seed, time, duration, aspect, hasFrom, hasTo, params16)` on the layer queued last.
   `pairId` = the timeline transition's id; `time` / `duration` come from `TransitionPhase.Seconds / DurationSeconds` (frame rate of the timeline).
2. Order: `DiligentRenderer.PairDrawOrder` makes the two clips of a pair adjacent in the queue (leaving first) at the place of the later one; other layers keep their relative order. A pair with
   a missing partner (Head / Tail) is left where it is.
3. `Frame/RenderCanvas.cpp`: a draw with a pair role is drawn (full effect chain as usual) into `PairMS/PairRT[role]` (canvas size and format, premultiplied, cleared to transparent) instead of the
   canvas. When the next draw is not the pair's other clip, or the frame ends, `finishPair` runs `CompositePair` (`Frame/PairComposite.cpp`).
4. `CompositePair`: resolves the role targets, draws a full canvas quad with the pair pipeline (`g_TexA` = leaving, `g_TexB` = arriving, params in `g_FxP[0..3]`, `g_Trans` = progress / hasFrom / hasTo /
   seed, `g_FxIn.xy` = time / duration, `g_TIn.x` = aspect), blended over the canvas with straight-alpha "over". Adjustment layers above it read the composited canvas.
5. `SRRenderer::GetTransitionPairPso`: head + `kPSPairDecl` + SparkyStd + source + `kPSPairMain`, built asynchronously when the host allows it. While it compiles, or when it failed, a cross dissolve of the two
   roles (`kPSPairFallbackSource`) is drawn and `legacy=pair shader not ready or failed` is logged. Errors are stored on the same `TransitionEffect` (`SR_GetTransitionError`).

## Fallbacks (visible, never a crash)
* Depth-tested layers (3D scene, scene view), meshes: drawn as plain layers with a cross dissolve, log `legacy=pair transitions are 2D only (or switched off), cross dissolve`.
* `SPARKYEDIT_FX_PAIR=off`: the same, for every pair transition.
* Old `SceneRenderer.dll` without the export: the clips play without the transition (log once) until `python BuildDlls.py --only renderer`.
* Role targets cannot be made: cross dissolve as above.

## Known limits (see the stage report)
* The role targets use the canvas colour format (the same one every layer pipeline draws into), not RGBA16F: values above 1.0 do not survive the role textures. Moving them to RGBA16F needs a second set of
  layer pipelines; recorded as a follow-up.
* The "fast path" (bind a role's own texture without a copy) is not built: every role costs one canvas-sized draw.
* Two canvas-sized targets per size are kept alive while pair transitions are used (not pooled).
