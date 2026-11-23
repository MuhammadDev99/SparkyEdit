# Stage 06 Report: Multi-pass effects

- **Date:** 2026-11-21
- **Commit / branch:** none (changed-files archive on top of `SparkyEdit_source (10)` + Stage 01 to 05)
- **GPU / driver:** not measured (no GPU, no .NET SDK, no shader compiler, no CMake build in the authoring environment)
- **Status:** `PARTIAL` (written and statically checked; nothing was compiled, no HLSL was compiled, nothing was rendered)

## What changed
- Planner (`Native/SceneRenderer/Frame/ChainPlanner.{h,cpp}`): `FxClass::SubPasses`, `PlanPass::IsMulti / SubPasses`; a multi pass effect is a **node** (never fused with a neighbour, ends a chain with a present pass, `<id>#<n>` in `FormatPlan`). `Dev/ChainPlannerTest.cpp`: 11 new cases (old and new pass).
- Native: `Frame/MultiPass.cpp` (new: `RunMultiPassNode`, `TrimMultiWorks`, `MultiWorkBytes`, `MultiNodeEstimate`, `FormatPlanNamed`), `Shaders/MultiPassShaders.h` (new: `FetchPremul`, `FetchPass`, `PassTexel`, `PassSize`), `Pipelines/EffectPipeline.cpp` (`GetSubPassPso`, `MultiPassEffectsEnabled`, `BuildLayerPso` takes the target format), `Api/Layers.cpp` (`SR_RegisterEffectPasses`, marker handling), `SceneRenderer.h` (`SRPassDesc`), `Internal/Types.h` (`SubPass`, `MultiWork`, `MultiPassResult`, report counters), `Internal/RendererContext.h`, `Frame/PassExecutor.cpp` + `Frame/InlinePasses.cpp` (nodes run in both paths, budget estimate, pool KB), `Frame/RenderCanvas.cpp` (plan line names the sub-passes, `M ... multi= multiSub=`), `CMakeLists.txt`.
- C#: `Features/Panels/EffectsPanel/EffectPasses.cs` (new: parse / validate / write `"passes"`, errors name the pass), `EffectLibrary.cs` (`Passes`, `IsMultiPass`, marker, project JSON), `DiligentRenderer.cs` (`SR_RegisterEffectPasses` P/Invoke + `NativePassDesc`, old DLL fallback), `McpCreate.cs` (`passes` accepted by `create_effect` / `preview_effect`).
- Guide / docs: `CreatorGuide.cs` section 2e MULTI PASS EFFECTS, `docs/writing-effects.md`, `docs/ai/INVARIANTS.md`, regenerated `docs/ai/generated/`.
- Showcase effects (`Effects/Multipass/`): `bloomhdr` (7 passes, Karis first downsample, dual Kawase, R11G11B10F pyramid, linear light, shoulder + `SpDither8`), `anamorphic`, `lensblur` (bokeh disc gather, optional `sparky:depth` rack focus), `frostedglass`.
- Tests: `tests/test_multipass.py` (new, 60+ checks), `tests/test_sparky_std.py` (showcase ids), `tests/test_depth_matte.py` (lensblur may carry `sparky:depth`).

## Design notes
- A multi pass effect reuses the Gaussian Blur's idea: a node with textures of its own (`MultiWork`, not pool textures), so the existing pool, cache and planner rules for ordinary passes are untouched. All sub-pass textures cover the node's input extent, so Stage 4 room (pad) in front of the node still maps correctly.
- Only the LAST sub-pass wraps strength and mask (generated main), so Strength / mask behave as for every effect without a wrapper in each pass.
- All sub-pass shaders compile with `SPARKY_HDR_FETCH` on: values above 1.0 survive between passes.
- Hidden "one effect = one pass" assumptions found and handled: `PassExecutor.cpp` `PoolPasses()`, the cache's `anyHost` test, `hostBytes` budget, `MpPoolKB`, `InlinePasses.cpp` budget, the Stage 8 warm up (skipped: no `Effect` to build alone).

## NOT done (deliberately, with the reason)
- `--fx-compile-test`, golden diff and `--fx-bench` do not exist (Stage 00 tooling was never built), so the cost targets (bloomhdr under 0.8 ms at 1080p / 2.2 ms at 4K) and "zero changes for old content" are NOT measured. By construction old content is unchanged: no marker = no new code path except the node check in the planner.
- Pad (`sparky:pad`) inside a multi pass effect is refused (clear error); a pad effect BEFORE a node works (the node follows the room).
- The static result cache does not keep a layer that has a node (reported as `why=` in the cache line). Re-running the passes of a paused clip is the cost.
- Pool budget: the estimate counts the nodes' textures and the layer is degraded like any other, but a node itself is never reduced below its input size (`why=pool budget` is not emitted for a node).
- `lensblur` uses a disc gather, not the Stage 04 `bokeh` texture; scatter-as-gather with shaped bokeh is a follow-up.

## Verification
| Check | Command | Result |
|---|---|---|
| Planner (old + new cases) | `g++ -std=c++17 -INative/SceneRenderer -INative/SceneRenderer/Frame Dev/ChainPlannerTest.cpp Native/SceneRenderer/Frame/ChainPlanner.cpp -o cpt && ./cpt Effects` | all checks passed |
| Stage 06 static checks | `python tests/test_multipass.py` | all passed |
| Earlier stages | `python tests/test_depth_matte.py`, `test_textures.py`, `test_pair_transitions.py`, `test_sparky_std.py` | all passed |
| Docs index | `python tools/gen_ai_index.py --check` | up to date |
| Native build | `python BuildDlls.py --only renderer` | **(unverified)** not run |
| C# build | `python run.py --no-run` | **(unverified)** not run |
| Shader compile of the four showcase effects | app, EffectPerformance log | **(unverified)** |

## Acceptance checklist
- [ ] Golden: 0 changes for old content (by construction only).
- [ ] `ChainPlannerTest` passes: **yes** (old and new cases).
- [ ] `bloomhdr` cost and shimmer: not measured.
- [ ] A multi pass effect after Chroma Key and before Vignette in one chain: planner case `2|9#5|4` and `1+3|9#5|6+3` pass; the look is NOT checked.
- [ ] Works on a 3D object (isolate) and on an adjustment layer: both paths call `RunMultiPassNode`; not run.
- [ ] Export 4K sizes follow the export size: sizes derive from the node's input size (`curW x curH`), which is the Stage 3 pass size; not run.

## Unverified
Everything that needs a compiler or a GPU: the C++ (new `MultiPass.cpp`, `GetSubPassPso`, executor wiring), the C# build, every HLSL pass, the R11G11B10F target on the real device, binding of extras (`g_TexB`, `g_TexC`, `g_AuxMatte`) in the layer layout, the dual Kawase look, firefly behaviour.
First things to do on Windows: build the renderer and the app, open the Effects panel, add Bloom HDR to a clip, read the EffectPerformance log (`P ... plan=...#bright|...`, `M ... multi=1 multiSub=7`).

## Follow-ups / notes for next stage
- Stage 07 (backdrop) can reuse `MultiWork` and the node mechanism: the backdrop is one more extra.
- A `--fx-compile-test` that compiles every sub-pass of every `.speffect` with `passes` would catch HLSL mistakes early.
