# Stage 08 Report: Temporal access (neighbouring frames)

- **Date:** 2026-11-22
- **Commit / branch:** none (changed-files archive on top of `SparkyEdit_source (10)` + Stage 01 to 07)
- **GPU / driver:** not measured (no GPU, no .NET SDK, no shader compiler, no CMake build in the authoring environment)
- **Status:** `PARTIAL` (written and statically checked; nothing was compiled, no HLSL was compiled, nothing was rendered or decoded)

## What changed
- Shader (`Shaders/LayerShaders.h`): `Texture2DArray g_AuxTime` in BOTH heads + `SparkyFxKeep()`, block `kPSTimeDecl`: `HasTemporal`, `TimeWindowMin`, `TimeWindowMax`, `FetchAt`, `FetchAtLerp`. `Shaders/SparkyStdUse.h`: marker `sparky:time`, `SparkySourceUsesTime` (counted by `SparkySourceUsesAux`, so the block rides with the aux block and every existing bind site), `SparkyTemporalEnabled()` (kill switch `SPARKYEDIT_FX_TEMPORAL`), `SparkyTemporalCapBytes()` (`SPARKYEDIT_FX_TEMPORAL_CAP_MB`, default 128).
- Native: `Frame/Temporal.cpp` (new: `PrepareTemporal`), `Api/Layers.cpp` + `SceneRenderer.h` (`SR_SetLastDrawTemporal`), `Internal/Types.h` (`DrawCmd::Tmp*`, `g_TParams.w` in `FillAuxConsts`), `Internal/RendererContext.h`, `Frame/EffectTextures.cpp` (dynamic variable, `BindTemporal`, bound/cleared inside `BindDrawAux`/`ClearDrawAux`), `Frame/RenderCanvas.cpp` (call before `PrepareChainPasses`, report line `T`), `Api/D3D12Api.cpp` (producer fence + consumer cross textures), `Frame/PassExecutor.cpp` (such draws are never kept by the static result cache), `CMakeLists.txt`.
- C#: `ShaderEffectDefinition.NeedsTime` / `TimeWindow` / `ParseTimeWindow`, `ClipResolver.TemporalStep` / `TemporalSeconds` (+ `ResolvedLayer.Fps`), `LayerDecoder.TryDecodeTemporal` / `TrimTemporalWindow`, `TemporalFrames` + `RenderItem.Temporal`, `DiligentRenderer.MarkTemporal` + P/Invoke, Effect Controls badge "uses frames -6...0", moving preview picture (`PreviewPictures.MotionFrame`, `EffectPreviewRenderer.MakeMotionWindow`).
- Self test: `SparkyEdit.exe --fx-temporal-test [video.mp4]` (`Dev/SelfTests/TemporalSelfTest.cs`, wired in `Program.cs`).
- Guide / docs: `CreatorGuide.cs` section 2g TIME, `docs/writing-effects.md`, `docs/ai/INVARIANTS.md`, `content_catalog.md`.
- Showcase (`Effects/Time/`): `echo`, `slitscan`, `timedisplace`, `motionsmear`. Tests: `tests/test_temporal.py`, `tests/test_sparky_std.py` (showcase ids).

## Design notes
- **No persistent ring.** Each frame the host decodes every offset of the layer's window (the union of its effects' windows) through one decoder stream per offset (owner id `clip + 1.5e9 + (offset+13)*1e6`) at source time = current + offset * step, clamped to the clip's source range. Playing forward each stream walks on by one picture, scrubbing and export ask for the same source times, so a frame is the same by any route (determinism by construction, no history).
- Offsets are in frames of the clip AS PLAYED: speed 2 steps two source frames, a reversed clip walks the file backwards (-1 = the picture the viewer saw one frame earlier). Verified in the pure self test and a Python mirror.
- `PrepareTemporal` copies the borrowed decoder pictures into one pooled `Texture2DArray` per draw with GPU copies (no readback, no decoder surface kept past the frame). `g_TParams.w` = 112 + first offset; `HasTemporal()` also requires an array of 2+ slices (`g_TParams.w` is a transition's own parameter in transition passes).
- Without frames (still, project clip, kill switch, older DLL, decode failure, window over the cap) `FetchAt` returns `Fetch(uv)`.
- VRAM cap 128 MB per layer: the host trims the window (past frames first, `TrimTemporalWindow`; 4K -> 4 frames), the renderer refuses a window over it (`T ... temporal=none why=over the VRAM cap`).
- The new `g_AuxTime` slot is another dynamic variable of the shared layout, like `g_AuxBackdrop` in Stage 07.

## NOT done (deliberately, with the reason)
- **NV12 zero-copy ring and half-resolution storage at 4K.** The decoder hands over RGB (B8G8R8A8) textures and a GPU copy cannot scale, so frames are stored as 8 bit BGRA (4 B/px, 8.3 MB at 1080p, half of RGBA16F, but not the 3 MB of NV12). At 4K the window is shortened instead of halved, so `temporal=halfres` is never logged. Needs a decoder change (keep NV12 surfaces / a blit) and is the follow-up for the memory acceptance item.
- **Persistent ring across frames.** Every frame re-requests every offset from its stream (cheap only while the streams walk forward). A real ring would decode 1 picture per frame instead of N; the cost now is N decoder streams (`VideoDecoderService.Capacity` is raised to 96).
- **Scrub quality mode (stride-2 taps)** and decode-ahead tuning for positive offsets: positive offsets work, but each scrub backwards costs a seek per stream.
- **Export-specific path:** export goes through the same `LayerDecoder`/planner with `preferProxy = false`; nothing was added for it beyond that.
- `FetchAt` returns the SOURCE, not the result of earlier effects (as specified).

## Tests run
| Check | Command | Result |
|---|---|---|
| Stage 08 static + emulation | `python tests/test_temporal.py` | all passed |
| Std library / showcase | `python tests/test_sparky_std.py` | 15 tests OK |
| Stage 05-07 / multipass / pair | `test_backdrop.py`, `test_multipass.py`, `test_pair_transitions.py` | all passed |
| Native build | `python BuildDlls.py --only renderer` | **(unverified)** not run |
| C# build | `python run.py --no-run` | **(unverified)** not run |
| HLSL compile of the four effects | `SparkyEdit.exe --fx-compile-test` | **(unverified)** |
| Pure self test | `SparkyEdit.exe --fx-temporal-test` | **(unverified)** |
| Determinism with a video | `SparkyEdit.exe --fx-temporal-test motion.mp4` | **(unverified)** |
| `--fx-bench` 1080p60 with one `echo` | | **(unverified)** not measured |

## Acceptance checklist
- [ ] Golden: 0 changes for pre-existing content (by construction: the block and bindings exist only for marked effects; the placeholder is the only new binding everywhere).
- [ ] Determinism self test: written, not run (hardware decode may differ by a level; the test reports this).
- [ ] 1080p60 with one `echo` real-time: not measured. Expected cost: 12 extra decoder streams (window -12..0 as shipped; echo with 4 echoes reads only -1..-4 but the marker declares -12..0, see risk 3).
- [ ] Speed 2x / reverse read the correct frames: pure mapping tested; decoder landing needs a video.
- [ ] 128 MB cap: enforced by trim (host) and refusal (renderer); NV12 storage and half-res not done.

## Risks to check first on the first real build
1. `CopyTexture` from the D3D12 shared decoder picture (B8G8R8A8, possibly typeless/shared-resource flags) into a `Texture2DArray` of the same format: the source state/flags and format compatibility are unverified. Failure shows as `T ... temporal=none why=...` and the effect falls back to the plain picture.
2. `g_AuxTime` as a new dynamic variable: every binding must hold a value at `CommitShaderResources` (`BindFxTextures` -> `BindTemporal` needs `EnsureFxDummy`, an R8 2D array: `GetDimensions` on it gives n = 1, which `HasTemporal()` treats as no frames).
3. The shipped effects declare a fixed window (`echo` and `slitscan`/`timedisplace` -12..0, `motionsmear` -8..0), so a layer with them always decodes the full window whatever the slider says. Narrow the marker if the benchmark shows it (`echo` at -6..0 is the spec's reference case).
4. `ClipResolver` `ResolvedLayer.Fps` is only set for video layers; a video asset behind a proxy with a different frame rate keeps the same source seconds, so offsets map by the timeline's rate.
5. `VideoDecoderService` keeps one clip per (file, owner): 13 offsets x several temporal layers can reach the clip capacity; it is raised to 96 once, and least recently used streams are evicted (a seek on next use).
6. `[unroll]` loops with `FetchAt` and a `GetDimensions` per call: the compiler should hoist it; if not, cache `n` in a global.

## Follow-ups / notes for next stage
- Decoder-side NV12 ring (copy from the hardware surface) and a persistent per-clip ring with `frame mod R` slots: one decode per frame instead of N.
- Stage 09 can reuse the `g_TParams.w` + dynamic array pattern.
