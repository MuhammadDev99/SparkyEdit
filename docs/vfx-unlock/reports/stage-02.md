# Stage 02 Report: Creator feedback loop

- **Date:** 2026-11-21
- **Status:** `PARTIAL` (written and statically reviewed without a Windows build; nothing was compiled or run)
- **GPU / driver:** not measured (no GPU / no .NET SDK in the authoring environment)

## What changed
- C# / MCP:
  - `Features/Mcp/Creator/PreviewOptions.cs` (new): parses and validates `preview` (`source`, `sourceB`, `frames` 3..24, `times`, `params`, `size`, `layout`) and `compare` (max 3 ids). No `preview` = `IsDefault` = the old fixed pictures.
  - `Features/Mcp/Creator/PreviewPictures.cs` (new): picture sources (`sample`, `alpha` procedural cut-out, `portrait` / `city` from `Resources/FxTestMedia/`, `asset:<name>` image assets, `clip:<id>`), cover-fit resampling, motion scores.
  - `Features/Mcp/Creator/PreviewAnalysis.cs` (new): shader kind (estimated from source), markers, cost hint, animation verdict.
  - `Features/Mcp/McpCreate.cs`: new tools `preview_effect` / `preview_transition`; `create_effect` / `create_transition` accept `preview` and `compare`. Schemas are built from JObjects (`EffectSchema`, `TransitionSchema`). Preview tools register a temporary id (`preview-tmp`) and always remove it again; nothing is persisted. Script entry points (`CreateEffectForScript`, ...) are unchanged.
  - `Features/Panels/EffectsPanel/EffectPreviewRenderer.cs`, `Features/Panels/TransitionsPanel/TransitionPreviewRenderer.cs`: `TryRenderCustom` (own picture, own parameter values, size x1 / x2). Each keeps one private timeline per size (clip and transition ids come from global counters). The cards' path (`TryRender`, `RenderAsync`) is untouched.
- Guide / docs: `CreatorGuide.cs` section 1a "ITERATE LIKE A VFX ARTIST"; `McpGuide.cs` (tool count 50), `McpServer.cs` instructions, `MCP_README.md`, `docs/ai/subsystems/mcp-and-scripting.md`; `docs/ai/generated/` regenerated.
- Tests: `tools/mcp_smoke_test.py` gains `preview_effect` / `preview_transition` checks (sheet returned, nothing kept, unknown key rejected, frames out of range rejected).

## Verification
| Check | Command | Result |
|---|---|---|
| Docs index | `python tools/gen_ai_index.py --check` | up to date |
| Std library tests | `python tests/test_sparky_std.py` | 15 OK |
| Smoke test syntax | `python -c "import ast..."` | OK |
| C# build | `python run.py --no-run` | **(unverified)** not run |
| MCP smoke test | `python tools/mcp_smoke_test.py` | **(unverified)** needs the running editor |
| Golden / compile / bench | Stage 00 tools | **(unverified)** Stage 00 harness does not exist yet |

## Acceptance checklist
- [ ] `create_*` without `preview` return the same images as before. By construction (the default path calls the old `TryRender` and the old `Strip`); **(unverified)** byte comparison.
- [ ] `preview_effect` with `clip:<id>` shows the user's frame and adds nothing to the panel or AppData. Implemented for image clips (the picture file) and video clips (the viewer's frame of the whole project at the matching times). **(unverified)**
- [ ] Timing and classification text matches the `EffectPerformance` log. **Not met as specified:** the C# side cannot read the renderer's `plan=` line or GPU timestamps, so the kind is estimated from the source and the time is the wall clock of the preview call (an upper bound, labelled as such). Needs a native export (`SR_Get...`) to do properly.
- [ ] 24 frames at medium size under about 5 s. **(unverified)** not measured.
- [x] Smoke test extended with one `preview_effect` and one `preview_transition` call.

## Unverified / risks
- Nothing was compiled. Check first: tuple deconstruction with mixed declaration and assignment in `CreateEffectAsync` / `CreateTransitionAsync`, `Components.All` / `Interpolation.Hold` overload of `ClipEffects.WithValue`, `SkiaSharp.SKBitmap.Decode(path)`.
- `portrait` / `city` need `Resources/FxTestMedia/*.png` from Stage 00; without them the tool answers with a clear message. The csproj does not copy that folder yet.
- A preview registers a temporary effect, so the Effects / Transitions panels may refresh briefly (`Changed` fires on register and revert).
- Colour parameters in `preview.params` take plain numbers (the `ParamValue` components); no hex strings.
- With `compare`, every row is one sheet line, so only as many moments as fit 1600 px are drawn (6 small, 3 medium).
- Preview of a video clip uses the viewer's full composite frame, not the isolated clip.
- Preview tools run on the UI thread while the render thread draws (as `create_*` did); 24 medium frames may hold the UI for a moment.

## Follow-ups
- Stage 00 first, for real golden / compile / bench checks and the test media.
- Native export for per-effect `plan=` and GPU time, to meet the specified cost text.
