# Renderer architecture: effect classification + pass planner (LOG ONLY, no rendering change)

> **Status: Implemented** — Historical design & verification notes (Stage 1 of the multi-pass effect renderer rewrite, already live in the codebase; kept as architecture reference, not a TODO).

Needs Stage 0 applied first (this stage edits `RenderCanvas.cpp` and `DiligentRenderer.EffectPerf.cs` on top of it).
Rendering is unchanged: `SPARKYEDIT_CHAIN_MODE` does not exist yet, the legacy path draws everything. This stage only adds log lines.

## What it adds

* **Classification** of every effect when it is registered (`SR_RegisterEffectShader`), on the final source (after the C# strength / pad wrapper), comments stripped:
  `samples` (calls `Fetch`), `pad`, `anim` (uses `e.time`, or `sparky:motion` / `sparky:automotion`), `host` (Gaussian Blur), and the optional `sparky:pointwise` override.
* **Planner** (`Frame/ChainPlanner.{h,cpp}`, pure CPU): splits a layer's chain into passes. A pass = one head (an effect that samples its input) + the pointwise effects behind it.
  A failed / unknown effect is left out. Gaussian Blur is its own pass; if it ends the chain, an empty "copy" pass follows (`-`).
* **Log**: a one-time classification table, and a `plan (multi pass renderer, NOT used yet)` line under `passes:` for every effect layer.

## Build

1. `python BuildDlls.py --only renderer` (CMake now lists `Frame/ChainPlanner.cpp`), then the normal C# build.
2. Optional offline check of the planner / classifier, no GPU needed (from the project root):
   `g++ -std=c++17 -INative/SceneRenderer Dev/ChainPlannerTest.cpp Native/SceneRenderer/Frame/ChainPlanner.cpp -o chainplannertest && ./chainplannertest Effects`
   Expected last lines: `47 effects: 27 sample their input, 20 are pointwise (of those 1 host pass), 3 use pad, 16 animated, 0 warnings` and `all checks passed`.
   (It reads the raw .hlsl files, so the 3 pad effects show their own Fetch count; in the renderer they are always `samples=1` because the strength wrapper adds a Fetch call.)

## Environment variables

| Variable | Value | Effect |
|---|---|---|
| `SPARKYEDIT_FX_CLASSIFY_ALL` | `1` | registers every library effect once (nothing is compiled), so the classification table lists all 47 and the SUMMARY line is complete. Without it only the effects used so far are listed. |

(the Stage 0 variables still work)

## What to check in the log (group EffectPerformance)

1. A block starting `EFFECT CLASSIFICATION`, one line per effect, e.g. `Sharpen   id=31 samples=1 fetchCalls=9 pad=0 anim=0 host=0 pointwiseMarker=0`.
   With `SPARKYEDIT_FX_CLASSIFY_ALL=1` the last line should read `SUMMARY registered=47 samples=27 pointwise=19 host=1 pad=3 animated=16`
   (pointwise 19 + host 1 = the 20 effects that never call Fetch). It appears once the first effect layer is drawn.
2. In `EFFECT LAYERS`, under `passes:` a new line, for the stress projects:
   * (a) 64 colour effects: `plan ...: 1 pass(es), 0 texture(s) | P0 [Brightness + Contrast + ... ] -> canvas | multi pass from stage 2`
   * (b) Chroma Key, Sharpen, Glow, RGB Split: `4 pass(es), 3 texture(s) | P0 [Chroma Key] -> texture | P1 [Sharpen] -> texture | P2 [Glow] -> texture | P3 [RGB Split] -> canvas | multi pass from stage 4 because of: pad (4)`
   * (c) 30 mixed spatial effects: about as many passes as there are sampling effects, colour effects fused into the pass of the effect in front of them.
   * (d) Glow + Motion Blur in a transition: `because of: pad (4), transition (7)`.
3. No effect is reported as "left out" unless it really does not compile.

If a plan looks wrong (an effect that should be fused got its own pass, or the other way round), send that layer's block and the classification line of the effect.

## Not done yet (by design)

Adjustment layers and isolated 3D objects are not in today's per layer report, so they get no plan line yet (the planner already supports them, Stage 5).
