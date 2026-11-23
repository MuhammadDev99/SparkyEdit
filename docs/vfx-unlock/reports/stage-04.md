# Stage 04 Report: Textures everywhere

- **Date:** 2026-11-21
- **Commit / branch:** none (changed-files archive on top of `SparkyEdit_source (10)` + Stage 01 to 03)
- **GPU / driver:** not measured (no GPU, no .NET SDK, no shader compiler, no CMake in the authoring environment)
- **Status:** `PARTIAL` (written and statically checked; nothing was compiled, no HLSL was compiled, nothing was rendered, `--tex-test` was not run)

## What changed
- Native (`Native/SceneRenderer`): `Frame/EffectTextures.cpp` (image sets as texture arrays: 8 bit and RGBA16F, mip chain, LUT strips, new export `SR_SetEffectTextureSetEx`; old export unchanged), `Frame/HalfFloat.h`, `Shaders/SparkyStdTex.hlsl` + `SparkyStdTex.gen.h` (generated), `Shaders/SparkyStdUse.h` (`SparkyStdTexText()`, `SparkySourceUsesTextures`), `Shaders/LayerShaders.h` (`kPSFxTexHelpers` shared by effect and transition declarations: `FxTexLod`, `FxTexAutoLod`, `FxTexSize`, `FxTexLayers`), `Pipelines/EffectPipeline.cpp`, `Pipelines/LayerPipeline.cpp`, `Pipelines/TransitionPipeline.cpp`, `Shaders/BlurShaders.h`, `Internal/RendererContext.h`, `SceneRenderer.h`, `CMakeLists.txt`, `tests/cpp/test_half_float.cpp`.
- C#: `EffectImageSets.cs` (relative `./` and AppData folders, `kind` images / lut / hdr, `gain`, `maxSize`, resize to the first image with a warning, path rules, kill switch `SPARKYEDIT_FX_TEX`), `CubeLut.cs` (.cube parser, strip layout, reference sampler), `PngDecoder.cs` (16 bit), `EffectLibrary.cs`, `TransitionLibrary.cs` (transitions parse `"textures"` with the same parser), `DiligentRenderer.cs` (`RegisterTransition` uploads a transition's sets, VRAM cap `SPARKYEDIT_FX_TEX_MB` default 256, sets nobody holds are dropped, kill switch).
- MCP / CreatorGuide:
  - `Features/Mcp/Creator/EffectTextureSources.cs` (new): the `textures` argument (`builtin:<set>`, `builtin:<set>/<file>`, `asset:`, `image:`, `file:`), copies into `Effects|Transitions/AI/<id>/<name>/`, built-in looks, `list_effect_textures` contact sheet.
  - `McpCreate.cs`: `textures` in both schemas, materialised before the shader is registered, copies taken back after a preview or a failed create of a new id (`FinishTextures`), notes and a warning for a declared but unused texture in the reply; tool `list_effect_textures`.
  - `PreviewPictures.cs`: `FindAssetFileAsync`. `CreatorGuide.cs`: new section 2c TEXTURES (the "No textures of your own" rule is gone), helper list read from `SparkyStdTex.hlsl` (`SparkyStdApi.TexGuideSection`), `list_effect_textures` in the tool list. `SparkyEdit.csproj` copies the `.cube` files, `LICENSES.md` and `SparkyStdTex.hlsl`.
- Showcase presets: effects `lightleak`, `lensdirt`, `filmlook` (`Effects/Stylize/`); pair transitions `filmburn`, `leakflash` (`Transitions/Pair/`).
- Tests / tools: `tools/gen_effect_textures.py` (the pack), `tools/gen_sparky_std.py` (also makes `SparkyStdTex.gen.h`), `Dev/SelfTests/TextureSelfTest.cs` (`--tex-test`), `tests/test_textures.py`, `tests/test_pair_transitions.py` and `tests/test_sparky_std.py` (six pair transitions, five more showcase ids), `tools/mcp_smoke_test.py` (texture cases).
- Docs: `docs/writing-effects.md` (Textures), `MCP_README.md`, `docs/ai/subsystems/content-effects-transitions-particles.md`, regenerated `docs/ai/generated/`, `Resources/EffectTextures/LICENSES.md`.
- Built-in pack (generated, CC0): `bluenoise`, `noise`, `grain`, `dust`, `leaks`, `burns`, `lensdirt`, `bokeh`, `luts` (six 33 grid `.cube` looks). The old `paper` set is untouched.

## Verification
| Check | Command | Result |
|---|---|---|
| Texture content, pack, wiring (static) | `python tests/test_textures.py` | all passed |
| Std library tests | `python tests/test_sparky_std.py` | 15 OK |
| Pair transition static checks | `python tests/test_pair_transitions.py` | all passed |
| Generated headers | `python tools/gen_sparky_std.py --check` | up to date |
| Docs index | `python tools/gen_ai_index.py --check` | up to date |
| MCP smoke script | `python -c "ast.parse"` on `tools/mcp_smoke_test.py` | syntax only; not run against an editor |
| Native build | `python BuildDlls.py --only renderer` | **(unverified)** not run |
| C# build | `python run.py --no-run` | **(unverified)** not run |
| Self test | `SparkyEdit.exe --tex-test` | **(unverified)** not run |
| HLSL compile (DXC / FXC) | Stage 00 `--fx-compile-test` | **(unverified)** the Stage 00 harness does not exist |
| Golden diff / bench | Stage 00 | **(unverified)** no harness |
| MCP smoke test | `python tools/mcp_smoke_test.py --edit` | **(unverified)** needs the editor |

## Measured performance & VRAM (1080p & 4K)
- Not measured. No GPU and no bench harness here.
- Estimated GPU memory of the whole built-in pack loaded at once, uncompressed with mip chains (`python tools/gen_effect_textures.py --list`): **43.1 MB** (bluenoise 0.08, noise 5.33, grain 10.67, dust 8.00, leaks 9.00, burns 6.00, lensdirt 2.25, bokeh 0.12, luts 1.65).
- A shader without `textures` gets no new code (`SparkyStdTexText()` is added only when the source contains `SPARKY_TEX_`), so unused features add zero passes and no compile time by construction.
- `lightleak` is pointwise (fuses into the pass before it, no extra pass). `lensdirt` (16 taps) and `filmlook` (gate weave) call `Fetch`: one extra pass each. `filmburn` / `leakflash` are one pair pass.

## Acceptance checklist
- [ ] Golden: 0 changes for pre-existing content (`paper` included). By construction: the old form (kind images, plain folder) keeps `maxSize` 8192 (`LegacyMaxSize`), the old native export and the old shader text; the kill switch never touches it. **(unverified)** no golden harness.
- [ ] A transition with textures renders in layer mode and pair mode. By design: `RegisterTransition` uploads the sets, the layer layout (`g_FxTex0..7`) is shared by every transition pipeline, `filmburn` / `leakflash` use it in pair mode. **(unverified)** no golden cases written, nothing rendered.
- [ ] `create_effect` with `from: "image:..."` copies the image, saves a relative folder and survives a restart. Code path written (`EffectTextureSources` + `PersistRuntime` keeps `textures`; `EffectLibrary` resolves `./` against `Effects\AI`); the copy / path logic is covered by `--tex-test`. **(unverified)** not run.
- [x] Path-escape attempts (`../`, absolute paths, drive letters, back slashes in `folder`; `builtin:../x`, relative and UNC `file:` paths) are rejected with a clear message: written and covered by `--tex-test`. **(unverified)** `--tex-test` not run.
- [ ] A `.cube` LUT matches a reference transform within 1/255 on a test ramp: `--tex-test` checks identity, a channel mix, a red / blue swap (all within 1/255) and a smooth curve (within 2/255, grid interpolation) through the same strip the GPU gets. **(unverified)** not run; the GPU side (`SpLutAt`) is the same maths but was not compiled.
- [ ] Memory < 64 MB GPU for the full pack: **43.1 MB** estimated, uncompressed. **Not measured.** Logged per set by `EffectTextures` ("about N MB on the GPU").
- [ ] Fidelity: no visible banding in dark gradients. HDR plates are 16 bit (RGBA16F), `lightleak` / `filmburn` / `leakflash` expose light with `1 - (1 - rgb) * exp(-light)`, `lightleak` and `lensdirt` and `filmlook` finish with `SpDither8`. **(unverified)** not looked at.
- [x] Max 4 sets per effect or transition, documented (guide, `writing-effects.md`, tool schema).

## Deviations from the plan
- **No GPU block compression (BC7 / BC4 / BC6H).** The pack is uncompressed (8 bit, RGBA16F for HDR and LUTs, mip chain), which is why the VRAM line says 43 MB and not the 4x to 8x smaller figure of the plan. `"compress": "auto" | "none"` is accepted and written but both mean uncompressed. Reason: no encoder or `.dds` / `.ktx2` loader could be tested here. The 64 MB goal is met without it by the estimate above. Follow-up if a bench shows cache pressure.
- No EXR input (16 bit PNG only). No `.ktx2` / `.dds`.
- The LRU cap evicts sets that no effect or transition holds any more (not by recency among live ones); a set that still does not fit is refused loudly, with the numbers.
- Replacing an existing AI effect with new `textures` overwrites its copied folder first; if the new version then fails to compile, the old copies are gone (a NEW id's copies are taken back). The old effect keeps working only for built-in sets.
- `SPARKYEDIT_FX_TEX=off` holds back the new features only (transitions with textures, `lut` / `hdr` sets, `./` folders); `paper` always loads.
- `leakflash` (pair) has no pixel position in `PairInput`, so it cannot call `SpDither8` (see the Stage 03 report); its light is smooth and exposed, not dithered.

## Risks / check first when building
- `EffectTextureSources.cs`: `Entry()` catches `FormatException`, `InvalidCastException`, `ArgumentException` for a wrong option type; Newtonsoft may throw `JsonException` for some conversions (check with a string for `channels`; `--tex-test` has that case).
- `McpCreate`: `FinishTextures` is called with the result of `OnUi(...)`; the preview deletes `Effects\AI\preview-tmp` after the renderer has released the slot (`RevertRuntime` runs inside `OnUi`). If a file is still open the delete is best effort and the folder is removed by the next call.
- `PreviewPictures.FindAssetFileAsync` hops to the UI thread; `MaterializeAsync` runs inside `RunGated` on a worker thread, which is why it is async.
- `SparkyStdTex.hlsl` helpers use `t.Load` / `GetDimensions` (SM 5, FXC compatible); `SpTexWrap` / `SpBlueNoise` are not tried in a real compile. `lensdirt` has a constant loop bound (3 plates); `filmburn` branches on `size.x > 1.5` for a missing set (fallback noise).
- The guide text is a C# raw string: `tests/test_textures.py` checks it contains no `"""`.
- Showcase shaders were checked against the declared parameters by `tests/test_textures.py` (a wrong parameter index in `leakflash` was found this way and fixed), not by a compiler.

## Follow-ups / notes for next stage
- Run, in this order: `python BuildDlls.py --only renderer`, `python run.py --no-run`, `SparkyEdit.exe --tex-test`, then `--fx-compile-test` once Stage 00 exists, then look at `lightleak`, `lensdirt`, `filmlook`, `filmburn`, `leakflash` on `portrait` and `city` with `preview_effect` / `preview_transition`.
- Stage 05 (depth / matte) will want more slots than 4 only if it adds image sets; it should keep texture slots `g_FxTex0..7` as they are (4 used by sets, the rest reserved) and take its own bindings for depth and matte.
- Golden cases to add when the harness exists: `paper` (unchanged), `lightleak` at 0 / 50 %, `filmburn` and `leakflash` at progress 0 and 1 (must equal the clips).
- BC7 / BC6H baking, if the bench asks for it.
