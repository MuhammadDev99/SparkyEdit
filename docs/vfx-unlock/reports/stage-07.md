# Stage 07 Report: Backdrop access

- **Date:** 2026-11-21
- **Commit / branch:** none (changed-files archive on top of `SparkyEdit_source (10)` + Stage 01 to 06)
- **GPU / driver:** not measured (no GPU, no .NET SDK, no shader compiler, no CMake build in the authoring environment)
- **Status:** `PARTIAL` (written and statically checked; nothing was compiled, no HLSL was compiled, nothing was rendered)

## What changed
- Shader (`Shaders/LayerShaders.h`): `g_AuxBackdrop` in BOTH heads + `SparkyFxKeep()`, block `kPSBackdropDecl`: `HasBackdrop`, `FetchBackdrop`, `FetchBackdropBlur`, `PictureToCanvas`, `SparkyBackdropInit`. `Shaders/SparkyStdUse.h`: marker `sparky:backdrop`, `sparky:backdrop-reach <percent>`, `SparkyBackdropEnabled()` (kill switch `SPARKYEDIT_FX_BACKDROP`), `SparkyBackdropText()`, `SparkyBackdropInitCall()`.
- Native: `Frame/Backdrop.cpp` (new: `DrawWantsBackdrop`, `BackdropRectOf`, `PlanBackdropGroup`, `EnsureBackdropTex`, `CaptureBackdrop`), `Frame/RenderCanvas.cpp` (capture before the last pass, constants, bind / clear, report line `B`), `Frame/EffectTextures.cpp` (dynamic variable, `BindBackdrop`), `Pipelines/EffectPipeline.cpp` (block + init call for marked passes, also the multi pass node build so it compiles), `Api/Layers.cpp` + `Internal/Types.h` (`UsesBackdrop`, `BackdropReach`), `Internal/RendererContext.h`, `CMakeLists.txt`.
- C#: `EffectLibrary.NeedsBackdrop`, "uses backdrop" badge (`EffectSectionView.cs`), preview rig for backdrop effects (`EffectPreviewRenderer.TryRenderBackdrop`: plate + rounded panel, `PreviewPictures.BackdropPanel`), a note in `preview_effect` (`McpCreate.cs`).
- Guide / docs: `CreatorGuide.cs` section 2f BACKDROP, `docs/writing-effects.md`, `docs/ai/INVARIANTS.md`, `content_catalog.md` (hand edited, see below).
- Showcase effects (`Effects/Backdrop/`): `glasscard`, `refracttitle`, `heathaze`, `lightwrap`.
- Tests: `tests/test_backdrop.py` (new), `tests/test_sparky_std.py` (showcase ids).

## Design notes
- The backdrop exists only in the layer's LAST pass (the draw onto the canvas): earlier passes run before the canvas has anything under the layer. There `HasBackdrop() = 0`. The `B` line says why when a layer asked and got none.
- Mapping without new constants for a matrix: the canvas pixel of the shaded pixel is `SV_POSITION` (exact for any transform, perspective included); other uvs use the local Jacobian of picture uv -> canvas pixels, computed at the top of main from derivatives.
- Constants reused in an effect pass (unused there before): `g_TIn` = copied rect (pixels), `g_Trans.zw` = canvas size, `g_TParams.z` = 1.
- Copy = rectangle of the padded quad + reach, MSAA resolved, copied to a pooled-by-size texture with a full mip chain. Consecutive backdrop layers with non overlapping rectangles share one copy (union at most 1.5 x the sum of the areas, at most 8 layers).
- `frostedglass` (Stage 06) was NOT changed: that would alter existing content. `glasscard` is the backdrop version.

## NOT done (deliberately, with the reason)
- **Adjustment layers and 3D objects (isolate)**: no backdrop (an adjustment layer's picture already is the canvas; the isolate case needs the canvas before the isolate's composite and is not written blind). They compile and see `HasBackdrop() = 0`.
- **Backdrop in every sub-pass of a multi pass effect**: only the final canvas draw has it.
- **HDR backdrop**: the canvas is the swap chain format (8 bit); the plan asked for RGBA16F.
- **Perspective accuracy**: exact for the shaded pixel, locally linear for other uvs (a large refraction offset on a strongly tilted layer is approximate).
- `--fx-compile-test`, golden diff and `--fx-bench` do not exist (Stage 00 tooling was never built): "0 changes for old content" holds by construction (no marker = two declarations per head, `SparkyFxKeep` adds a constant 0), NOT measured; cost not measured.
- `docs/ai/generated/*` could not be regenerated (`tools/gen_ai_index.py` is not in the archives): only `content_catalog.md` got the four effects by hand. Run `python tools/gen_ai_index.py` on the real tree.
- Coverage of the real source: `SparkyEdit_source.zip` was not among this upload, so edits were made on the files the earlier stage archives contain. `SceneMath.h` (Mat4, Mul) was not available to read.

## Verification
| Check | Command | Result |
|---|---|---|
| Stage 07 static checks | `python tests/test_backdrop.py` | all passed |
| Std library / multipass / pair | `python tests/test_sparky_std.py`, `test_multipass.py`, `test_pair_transitions.py` | all passed |
| Planner | `g++ ... Dev/ChainPlannerTest.cpp ...` | all checks passed (planner untouched) |
| `test_depth_matte.py`, `test_textures.py` | | not runnable here (files of the base tree missing) |
| Native build | `python BuildDlls.py --only renderer` | **(unverified)** not run |
| C# build | `python run.py --no-run` | **(unverified)** not run |
| Shader compile of the four effects | app, EffectPerformance log | **(unverified)** |

## Acceptance checklist
- [ ] Golden: 0 changes for old content (by construction only).
- [ ] Frosted panel over moving footage, aligned when moved, scaled, rotated, in perspective: mapping emulated numerically for rotate + scale only; not rendered.
- [ ] Under / over adjustment layers in the expected order: backdrop = what is below in draw order (the copy is taken at the layer's turn); adjustment layers themselves have none; not run.
- [ ] Cost note: one MSAA resolve (once per group) + one rect copy + mips per backdrop layer; not measured.

## Risks to check first on the first real build
1. `g_AuxBackdrop` is a new DYNAMIC variable of the shared layout: every binding must hold a value at `CommitShaderResources` (`BindFxTextures` -> `BindBackdrop` needs `Dummy`).
2. `CopyTexture` from the canvas into a texture with `MISC_TEXTURE_FLAG_GENERATE_MIPS` (format must match the swap chain format; some formats cannot be render targets) and `GenerateMips` between copy and draw on D3D12.
3. The render target rebind after `CaptureBackdrop` (viewport, scissor, depth) and that `bound = nullptr` forces the pipeline to be set again.
4. `static` globals in HLSL assigned in main (`SparkyBackdropInit`) and derivatives: check the compiler accepts them in the generated main.
5. Preview rig: `Timeline.EnsureTrackExists(1)` and the layer / clip mapping were written without seeing `SceneBuilder`.

## Follow-ups / notes for next stage
- Stage 08 (temporal) can reuse `BindBackdrop`'s pattern for a frame ring.
- Isolate / adjustment backdrop, HDR canvas copy and a golden test with a title over `city` once Stage 00 media exists.
