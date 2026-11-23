# Stage 01 Report: Sparky standard shader library (SparkyStd)

- **Date:** 2026-11-21
- **Status:** `PARTIAL` (written and statically verified without a Windows build; GPU, compiler and golden checks are not run yet)
- **GPU / driver:** not measured (no GPU in the authoring environment)

## What changed
- Native: `Shaders/SparkyStd.hlsl` (new, the library, 89 documented functions), `Shaders/SparkyStd.gen.h` (new, generated, 2 chunks), `Shaders/SparkyStdUse.h` (new: `SparkyStdText()`, kill switch, `sparky:linear` helpers), `Shaders/LayerShaders.h` (`Fetch` clamp only skipped under `SPARKY_HDR_FETCH`), `Pipelines/EffectPipeline.cpp` (`MultipassPreamble` + new `PlainPreamble`, used by the solo and chain builds), `Pipelines/TransitionPipeline.cpp` (plain and last-pass transition), `CMakeLists.txt`.
- Build: `tools/gen_sparky_std.py` (generator + `--check`), `BuildDlls.py` (regenerates before hashing renderer sources), `SparkyEdit.csproj` (copies the .hlsl to `Resources/Shaders/`).
- C# / guide: `Features/Mcp/Creator/SparkyStdApi.cs` (new), `Features/Mcp/Creator/CreatorGuide.cs` (`Text` is now built; section 2b STANDARD LIBRARY with generated list, two examples, "do not write your own hash", Sp-name rule).
- Showcase: effects `inkbleed`, `heatdistort`, `cinegrade`; transition `organicdissolve`.
- Tests: `tests/test_sparky_std.py` (15 checks).
- Docs: `docs/writing-effects.md`, `docs/ai/subsystems/content-effects-transitions-particles.md`, `docs/ai/INVARIANTS.md`, regenerated `docs/ai/generated/`.

## Verification
| Check | Command | Result |
|---|---|---|
| Library / generator / content checks | `python tests/test_sparky_std.py` | 15 tests OK (purity, naming, constant loops, `@api` lines match definitions, minimum set, AgX matrices inverse, OKLab round trip, no reserved-name clashes, showcase calls only real functions, header fresh and under MSVC limits) |
| Header fresh | `python tools/gen_sparky_std.py --check` | up to date |
| AI index | `python tools/gen_ai_index.py` (then regenerated) | written; `SPARKYEDIT_FX_STD` appears in `envvars.md` |
| Native build | `python BuildDlls.py --only renderer` | **(unverified)** not run |
| C# build | `python run.py --no-run` | **(unverified)** not run |
| Shader compile (DXC ps_6_0 / FXC ps_5_0) | `SparkyEdit.exe --fx-compile-test` | **(unverified)** the Stage 00 harness does not exist in this source yet |
| Golden diff, bench | Stage 00 tools | **(unverified)** same reason |

## Design notes
- Existing content is untouched by construction: the library only adds definitions with `Sp` / `SP_` names (none used by any built-in file, checked by the test); `Fetch` is byte-identical unless a shader contains `sparky:linear`.
- Library text is inserted once per shader after the declarations. Transition sources get `#line 1` before them so compiler messages keep counting the transition's own lines. Effects already get `#line 1` from `Wrap()`.
- `sparky:linear` is the opt-in for README rule 10 (unclamped HDR between passes). The 8-bit / YUV paths still clamp. The plan's audit of `kPSEffectMpFetch` / `kPSTransitionMpFetch` found no `saturate` on colour (only on uv); the clamp was in `Fetch` of the head.
- Library is about 19.6 KB condensed, so the "strip unused functions" fallback is not implemented. Revisit if `--fx-bench` shows more than 5% compile time growth.
- `SpSdStar` takes a `sharpness` 0..1 (0 = polygon, 1 = needle) instead of the star's inner radius, so it has no singular range.

## Unverified
- HLSL syntax under real DXC / FXC: no compiler was available. Constructs were kept conservative (no vector ternaries, constant loops, `const` locals). Fix any compile error in `SparkyStd.hlsl` and rerun `gen_sparky_std.py`. Overloads `SpPerlin` / `SpFbm` (float2 / float3) are legal in HLSL but are the first thing to check if DXC complains.
- Showcase look and performance (`organicdissolve` burn colours, `heatdistort` strength): numbers are tuned by reasoning, not by eye.
- The `compile time < 5%` and `0% runtime regression` acceptance items need `--fx-bench`.

## Follow-ups
- Stage 00 first if you want the safety net (compile test, golden diff, bench) before trusting this.
- Stage 02 can reuse `SparkyStdApi` for classification text.
