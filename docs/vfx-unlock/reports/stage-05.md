# Stage 05 Report: Depth and matte inputs

- **Date:** 2026-11-21
- **Commit / branch:** none (changed-files archive on top of `SparkyEdit_source (10)` + Stage 01 to 04)
- **GPU / driver:** not measured (no GPU, no .NET SDK, no shader compiler, no CMake in the authoring environment)
- **Status:** `PARTIAL` (effects only; written and statically checked; nothing was compiled, no HLSL was compiled, nothing was rendered)

## What changed
- Native (`Native/SceneRenderer`): `Shaders/LayerShaders.h` (`g_AuxDepth` / `g_AuxMatte` in BOTH heads + `SparkyFxKeep()`, `kPSAuxDecl`: `HasDepth`, `HasMatte`, `FetchDepth`, `FetchMatte`, `DepthNormal`), `Shaders/SparkyStdUse.h` (markers, `SparkyAuxText()`, kill switch `SPARKYEDIT_FX_AUX`), `Frame/EffectTextures.cpp` (dynamic variables, placeholders, `BindAux` / `BindDrawAux` / `ClearDrawAux`), `Internal/Types.h` (`DrawCmd::Aux*`, `FillAuxConsts`, `ShaderEffect::UsesDepth/UsesMatte`), `Internal/RendererContext.h`, `Api/Layers.cpp` (`SR_SetLastDrawAux`, `ImportAuxTexture`), `SceneRenderer.h`, `Pipelines/EffectPipeline.cpp` (aux block only for marked passes), `Frame/ChainPlanner.cpp` (`FetchMatte` = a sampling effect), `Frame/PassExecutor.cpp` + `Frame/RenderCanvas.cpp` (constants, bind / clear per draw, cache key), `Api/D3D12Api.cpp` (fence wait and COMMON hand back for aux decoder pictures).
- C#: `EffectLibrary.cs` (`NeedsDepth` / `NeedsMatte`), `DepthView.cs` (`TryGetDepthMedia`, independent of the depth view switch), `LayerDecoder.cs` (`TryDecodeDepth`: second stream, same source seconds, own owner id; `AuxHints`), `IPreviewRenderer.cs` (`RenderItem.Depth`), `DiligentRenderer.cs` (`SR_SetLastDrawAux` import, `MarkAux`), `EffectSectionView.cs` ("uses depth / matte" badge with the hint).
- MCP / CreatorGuide: section 2d DEPTH AND MATTE.
- Showcase presets: effects `depthfog`, `relight`, `depthglitch`, `subjectglow` (`Effects/Depth/`).
- Tests / tools: `tests/test_depth_matte.py` (new), `tests/test_sparky_std.py` (showcase ids).
- Docs: `docs/writing-effects.md`, `docs/ai/INVARIANTS.md` (aux layout), regenerated `docs/ai/generated/`.

## NOT done (deliberately, with the reason)
- **Pair transitions** (`FetchDepthFrom/To`, `depthreveal`, `subjectfirst`): each clip's aux must be drawn into canvas space with the colour's transform, a new pass family in the pair path; not written blind. Layer transitions stay frozen by the contract.
- **16 bit depth, bilateral upsample, per-source normalisation bounds** (`depth_worker.py` / `DepthStore`): depth is the existing 8 bit gray media; `DepthNormal` smooths over taps to hide the steps. The acceptance items on 16 bit fidelity and haloing are therefore OPEN.
- **Matte pictures** (SAM caches): the alpha path (roto, keyed footage, PNG cut-outs) works by design; `g_AuxMatte` and flag 4 are in place but nothing feeds a matte picture.
- **3D isolate / adjustment layer / text depth**: not bound (those draws see `HasDepth() = 0`).
- MCP preview sources `portrait` / `city` with depth (needs Stage 00 media, which does not exist in this tree).
- `--fx-compile-test`, golden diff, `--fx-bench`, flicker self test: Stage 00 tooling was never built.

## Verification
| Check | Command | Result |
|---|---|---|
| Stage 05 static checks | `python tests/test_depth_matte.py` | all passed (layout in both heads, kill switch, API vs P/Invoke arity, effects, DepthNormal sign convention emulated) |
| Textures / pair / std library | `python tests/test_textures.py`, `test_pair_transitions.py`, `test_sparky_std.py` | all passed / 15 OK |
| Docs index | `python tools/gen_ai_index.py --check` | up to date |
| Native build | `python BuildDlls.py --only renderer` | **(unverified)** not run |
| C# build | `python run.py --no-run` | **(unverified)** not run |
| Shader compile | `--fx-compile-test` | **(unverified)** does not exist (Stage 00) |

## Acceptance checklist
- [ ] Golden: 0 changes for old content. By construction (no marker = no new text except two declarations per head; `SparkyFxKeep` adds a constant 0), NOT measured.
- [ ] `--fx-compile-test` for every family: not run.
- [ ] `depthfog` on `portrait`: not run. Without depth it returns the picture unchanged (checked in the source).
- [ ] No flicker (< 2 %): not run; depth is not yet normalised per source.
- [ ] Depth after Glow aligned: by design (picture-space uv); not rendered.
- [ ] 16 bit fidelity / bilateral upsample: open.
- [ ] `--fx-bench` < 1.2 ms: not run.

## Risks to check first on the first real build
1. `g_AuxDepth` / `g_AuxMatte` are new DYNAMIC variables in the shared layout: any pipeline that shares it and was built without them fails at `CommitShaderResources` if a binding never got a value (`BindFxTextures` -> `BindAux` needs `Dummy`, created in `LayerPipeline.cpp` before the first SRB).
2. The decoder's second stream of the same service (`owner + 1e9`): confirm its ring does not stall the colour stream.
3. D3D12: the aux pictures take part in `WaitProducers` / `SignalConsumers` through `AuxFence` / `AuxCross*`.
