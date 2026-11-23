# Stage 03 Report: Pair transitions

- **Date:** 2026-11-21
- **Status:** `PARTIAL` (written and statically reviewed without a Windows build; nothing was compiled, no HLSL was compiled, nothing was rendered)
- **GPU / driver:** not measured (no GPU, no .NET SDK, no shader compiler in the authoring environment)

## What changed
- Native (`Native/SceneRenderer`):
  - `Shaders/LayerShaders.h`: `kPSPairDecl` (`PairInput`, `FetchFrom`, `FetchTo`, `SparkyPairOver`, `MakePairInput`), `kPSPairMain`, `kPSPairFallbackSource` (cross dissolve).
  - `Pipelines/TransitionPipeline.cpp`: `GetTransitionPairPso` (async when the host allows; cross dissolve stand-in while compiling / on failure; errors stored on the same `TransitionEffect`).
  - `Frame/Canvas.cpp`: `EnsurePair` (two canvas-sized role targets + MSAA twins, binding, constants).
  - `Frame/PairComposite.cpp` (new, in CMake): `CompositePair`.
  - `Frame/RenderCanvas.cpp`: role draws into `PairMS/PairRT`, `finishPair` (at the top of the loop when the next draw is not the partner, and at the end of the frame), 2D-only fallback to a cross dissolve, kill switch `SPARKYEDIT_FX_PAIR=off`, text layers with a pair role go through their render target.
  - `Api/Layers.cpp`, `SceneRenderer.h`: new export `SR_SetLastDrawPairTransition` (`SR_SetLastDrawTransition` unchanged). `Internal/Types.h`, `Internal/RendererContext.h`: `DrawCmd` pair fields, `TransitionEffect::PsoPair`, pair resources.
- C#:
  - `TransitionLibrary.cs`: `TransitionMode`, `TransitionDefinition.Mode`, `MaxPairParams = 15`, `ParamLimit(mode)`, `"mode"` parsing and validation (entry point must match the mode, comments ignored), embedded JSON carries `"mode"`.
  - `Transition.cs` (`TransitionSettings`): values 5..15 as init-only `P4..P14` (positional constructor unchanged). `TransitionSettingsMath`, `Save.Mapper.cs`, `TransitionControlsContext.cs`: loops go to 15 (layer transitions leave the extra values at 0, so nothing new is stored for them).
  - `ClipResolver.cs`: `TransitionPhase.Seconds / DurationSeconds`.
  - `DiligentRenderer.cs`: `[DllImport]`, `MarkPairTransition`, `PairDrawOrder` (the two clips of a pair adjacent, leaving first), `s_pairEntryPoint` (old DLL: soft fail).
  - `McpCreate.cs`: `mode` in the `create_transition` schema, `p0..p14` keys for `preview.params`, a warning when parameters were left out.
- Content: `Transitions/Pair/` `lumamatte`, `inkmix`, `refract`, `lightburn` (data only).
- Docs / tests: `CreatorGuide.cs` section 2a, `docs/pair-transitions.md`, `docs/writing-effects.md`, `content-effects-transitions-particles.md`, regenerated `docs/ai/generated/`, `tests/test_pair_transitions.py`, `tests/test_sparky_std.py` (showcase list).

## Verification
| Check | Command | Result |
|---|---|---|
| Pair static checks (content, HLSL contract, wiring) | `python tests/test_pair_transitions.py` | all passed |
| Std library tests | `python tests/test_sparky_std.py` | 15 OK |
| Docs index | `python tools/gen_ai_index.py --check` | up to date |
| Native build | `python BuildDlls.py --only renderer` | **(unverified)** not run |
| C# build | `python run.py --no-run` | **(unverified)** not run |
| HLSL compile (DXC / FXC) | Stage 00 `--fx-compile-test` | **(unverified)** the Stage 00 harness does not exist |
| Golden diff | Stage 00 | **(unverified)** no harness |
| `--scene-test` adjacency case | not written | **(unverified)** see follow-ups |

## Acceptance checklist
- [ ] Golden: 0 changes for existing transitions. By construction: layer mode keeps its code path (`MarkTransition` only branches on `Mode == Pair`); `needsRt` gains `PairRole >= 0` which is -1 for every existing layer. **(unverified)**
- [ ] Progress 0 / 1 equal the clips. By construction in all four shaders (reveal 0 / 1, glow and bend terms 0 at the ends, premultiplied mix). Not checked automatically: needs `--fx-golden`.
- [ ] Head / Tail render. `hasFrom` / `hasTo` are set per phase; the missing side is transparent. **(unverified)**
- [ ] Different sizes / moved clips cut in canvas space: yes by design (roles are canvas-sized). **(unverified)**
- [ ] Clip with effects shows them in `FetchFrom` / `FetchTo`: the role is drawn with its full effect chain (texture passes run before the canvas loop as always). A layer with effects AND a pair role takes the ordinary effect path, not the Stage 7 transition pass. **(unverified)**
- [ ] Export matches preview; broken shader falls back to a cross dissolve with a log line and `SR_GetTransitionError` text. By design. **(unverified)**
- [ ] Cost < 0.8 ms at 1080p / < 2.5 ms at 4K. **Not measured.**
- [ ] **HDR preservation: not met by design.** The role targets use the canvas colour format (the swap chain's), the only format the existing layer pipelines can draw into. Values above 1.0 are clipped when a clip is drawn into its role. Needs a second set of layer pipelines for RGBA16F (follow-up). `lightburn` therefore tonemaps display-referred values.
- [ ] Old projects open and play identically. `TransitionSettings` equality / saving unchanged for layer transitions. **(unverified)**

## Deviations from the plan
- No RGBA16F role textures (above) and no fast path that binds a clip's texture directly (`fastpath=1`): every role costs a canvas-sized draw. No pool / static cache use: two dedicated targets per canvas size.
- `PairInput` has no pixel position, so the shaders cannot call `SpDither8`. Add `pixel` to `PairInput` later if banding shows.
- `TransitionControlsPanel`: only the loop limit was raised to 15; no scrolling / colour / point widgets were added (transitions have no colour or point param types today). **(unverified)** the panel layout with 15 rows.

## Risks / check first when building
- `MapHelper<Consts>` cast `static_cast<Consts*>(cb)`; `Dummy`, `FxDiagNow` usage in `PairComposite.cpp`.
- `DiligentRenderer.PairDrawOrder` is `internal static` and uses `IsPairLayer` (private static): fine in one class.
- The pair composite is drawn at the position of the arriving clip; items of other tracks between the two clips (rare) move behind the pair.
- A pair role cleared with `ClearRenderTarget` while the canvas depth buffer stays bound: same as the blend-mode isolate target.
- Blend mode of a pair clip is ignored (the shader composites it).

## Follow-ups
- `--scene-test` case: two clips of one pair adjacent with another layer between them; Head / Tail.
- RGBA16F roles; fast path; pooled targets; golden cases at progress 0 / 1 for the four showcase transitions.
