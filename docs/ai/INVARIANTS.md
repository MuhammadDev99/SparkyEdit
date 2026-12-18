# Invariants and traps

Each rule says where it is stated in code, so you can read the source of truth. Break one only deliberately.

## Threading
- **UI thread owns the model.** `TimelineEditor`, the asset pool and `ChangeTracker` are touched on the UI thread only. Background work gets copies (`LayerSource`, `PlannedFrame`, `PointTrackRequest`, `SpatialDesc` are all "copied out / frozen on the UI thread"). Source: summaries of `LayerDecoder`, `PointTrackJob`, `SpatialTypes`.
- **Scripts hop to the UI thread** through `Ui.Run` (`Features/Panels/ScriptPanel/Api/Ui.cs`). The token is per run, so an abandoned script cannot edit the project under a newer run.
- **`RenderThread` is the only GPU thread** (`PlaybackPipeline/GpuRendering/RenderThread.cs`). It replaced the render lock and `GpuGate`: hand work over (`Post` = do not wait, `Invoke` = wait, inline if already on it), never lock around renderer calls. UI-thread / Scene Viewer work goes to the urgent queue, camera viewer work to the normal one; the loop alternates.
- **AI models:** lock order is `SwitchGate` then a worker's own gate; a worker never takes `SwitchGate` while holding its gate (`AiModelManager.cs`).
- **3D audio has no fallback:** a hop not ready when the audio thread needs it is silence (counted by `SpatialDebug`), never a different sound (`SpatialLive.cs`).

## Undo / history (banner: `TimelinePanel/Core/Blueprint/History.cs`)
1. History records EDIT state only: selection, playhead, tool, snapping never create an entry, and undo never touches selection.
2. Entities are referenced by instance: undoing a delete reinserts the SAME `Clip`, so ids and transition links stay valid.
3. Tracks are referenced by INDEX (they are auto-pruned and recreated); undo re-resolves with `Timeline.EnsureTrackExists(index)`.
4. Undo/redo run in a tracked scope with recording suppressed.
5. History is linear; a new entry truncates redo. Limits: 1,000 entries, 128 MB (`HistoryLimits`).
Every model change must be inside `TimelineEditor.Track(...)`; otherwise there is no undo and no UI refresh.

## Project file (banner: `Features/Shared/Services/SaveService/Save.Blueprint.cs`)
1. Edit state only; no selection, hover, tool, undo history.
2. The live model is never serialized directly; everything goes through DTOs, so renaming a C# property cannot change the file.
3. References are by id (assets, clips) or index (tracks).
4. Load builds the whole project in memory and swaps at the end; a bad file never leaves a half project.
5. Snapshot on the UI thread, serialize and write on a background task.
6. Writes are atomic (temp file, then move).
7. UTF-8 indented JSON with enum NAMES: never rename an enum member (`FrameRate`, `ClipType`, `LabelColor`, `TransitionType`, ...), effect id or parameter key without a migration.
Note: the banner lists "planned" file names under `Features/SaveService/`; the real files are in `Features/Shared/Services/SaveService/` (`Save.Service.cs`, `Save.Mapper.cs`, `Save.Library.cs`, ...).

## Native boundary
- Export added / renamed / removed in `Native/` => matching C# `extern` in the same commit => `python BuildDlls.py` => C# build. `run.py` rebuilds a changed native DLL automatically by content hash.
- `DiligentRenderer` has `s_*EntryPoint` flags (e.g. `s_effectDiagEntryPoint` in `DiligentRenderer.EffectPerf.cs`) that turn a feature off when the loaded native DLL lacks the export, so a new C# build still runs with an older DLL. Keep that pattern for new optional exports.
- `RenderBackend` picks D3D12 (falling back to D3D11) on Windows, and Vulkan (`SR_InitVulkan`) on Linux.
- `VideoDecoder_Linux.cpp` layout constants (`kLayoutBgra=0`, `kLayoutNv12=1`, `kLayoutI420=2`) must match `SRLayout` in `Native/SceneRenderer/SceneRenderer.h` and `PictureLayoutOf` in `LayerDecoder.cs`.
- On Linux, `Native/SceneRenderer/Api/VkAdapterLookup.cpp` exports `VK_LAYER_SPARKY_device_select` so Diligent, Veldrid, and Avalonia share the GPU chosen by `SPARKYEDIT_VK_PCI_SLOT`. On multi-GPU Linux setups where `physicalDevices[0]` cannot present to X11, `VeldridSurfaceTarget` falls back to headless Vulkan + X11 blit.
- A running SparkyEdit locks its DLLs on Windows: close it before `BuildDlls.py`.
- Struct mirrors (`NativeAudioRT.cs`, `NativeTracker.cs`) must match the C++ headers exactly (pack 4, 4 byte fields for AudioRT).

## Effects and rendering (`docs/writing-effects.md`)
- An effect calling `Fetch(...)` is a pass head (costs a pass); one using only `e.color` is pointwise and fused. `// sparky:pointwise` only if `Fetch(e.uv)` is the sole call.
- An effect that moves or spreads pixels needs `// sparky:pad` (the host writes room into floats 7 and 8, so parameters start at float 9) plus a reach (`// sparky:reach` or an `EffectReach.s_movers` entry).
- `// sparky:frame` for effects relative to the picture rectangle on 3D objects; `// sparky:cuts` when the effect makes parts transparent.
- `mode=PLAIN` in the `EffectPerformance` log means effects did not run that frame and `why=` says why; this is never silent.
- SparkyStd (`Native/SceneRenderer/Shaders/SparkyStd.hlsl`) is Fetch-free and Sp-prefixed: no `Fetch`, no textures, no `e.` / `t.` inputs, names start with `Sp` / `SP_`, loops have constant bounds, derivatives only in `...Aa` helpers. Edit the .hlsl, then run `python tools/gen_sparky_std.py` (the generated `SparkyStd.gen.h` is committed).
- `// sparky:linear` in a shader = `Fetch()` of pass textures is unclamped (`SPARKY_HDR_FETCH`); without it the clamp stays, so old content is bit-identical.

## Content and AI workers
- Content files are discovered recursively under `Effects/`, `Transitions/`, `Particles/` and in `%AppData%\SparkyEdit\...`; `.speffect` / `.sptrans` shader paths are relative to the file.
- Fonts: the Text tool lists fonts at start, so a font installed in the same session needs a restart.
- A worker process being up means its model is loaded; ending the process ejects it.

## Documentation sync points
- `ScriptGuide.md` and `ScriptGuide.cs` must contain the same text. New script API or MCP tool => update `McpGuide.cs`, the `McpServer.Instructions` tool map, and `MCP_README.md`.
- Build before trusting assumptions about uncompiled paths (`python run.py --no-run` / `python tools/run_tests.py --fast`).

## Aux layout (Stage 05)
* Every shader head that shares the layer layout (`kPSTransitionHead` and the head at the top of `LayerShaders.h`) declares `Texture2D g_AuxDepth, g_AuxMatte` after `g_FxTex7` and keeps them alive in `SparkyFxKeep()`. Both are DYNAMIC variables in `FxApplyLayout`; every binding gets the 1x1 placeholder in `BindFxTextures` and a draw with real pictures binds them just before `CommitShaderResources` and clears them after `Draw` (`BindDrawAux` / `ClearDrawAux`).
* `g_TParams.xy` of an EFFECT pass = what aux exists (`FillAuxConsts`); `g_TParams` is only a transition's input otherwise, and no pass carries both.
* The helper block `kPSAuxDecl` is added only when an effect of the pass carries `sparky:depth` / `sparky:matte`; layer and pair transitions never get it.

## Backdrop layout (Stage 07)
* `Texture2D g_AuxBackdrop` sits in every head that shares the layer layout (after `g_AuxMatte`), is kept alive by `SparkyFxKeep()` and is a DYNAMIC variable (`FxApplyLayout`); every binding starts with the placeholder (`BindFxTextures` -> `BindBackdrop`).
* Only the draw that asked binds the real copy (`BindBackdrop` before `CommitShaderResources`) and puts the placeholder back after `Draw`: `BackdropTex` is rewritten by the next capture.
* A backdrop draw uses `g_TIn` (copied rect, canvas pixels), `g_Trans.zw` (canvas size) and `g_TParams.z` (= 1) of the effect pass; `kPSEffectMpFetch` only reads `g_Trans.xy`, a transition never carries a backdrop.
* `SparkyBackdropInit(i.Pos, uv)` must stay at the top of the generated main (derivatives); the block `kPSBackdropDecl` is added only for a marked pass.

## Multi pass effect nodes (Stage 06)
* A `ShaderEffect` with `MultiPass` (source marker `sparky:multipass`, pass table from `SR_RegisterEffectPasses`) has NO `Effect` function and no pipelines of the usual kind: `FxClass::SubPasses > 0` makes the planner emit an `IsMulti` node (never fused, ends a chain with a present pass). Without a valid table it is `Failed`.
* One pipeline per sub-pass, cache key `mp:<effect>#<pass>` in `EffectChains` (`GetSubPassPso`); only the LAST sub-pass wraps strength + mask (`SparkyMaskCoverage`) and always renders RGBA16F; earlier ones may be R11G11B10F. `SPARKY_HDR_FETCH` is always on for them.
* Constants of a sub-pass: slot 0 = the effect's values and mask; `g_Trans.xy` = room of every texture of the node, `g_Trans.zw` = texel of the pass's own target; extras travel as `g_TexB`, `g_TexC`, `g_AuxMatte` (so `sparky:matte` effects get 2 extras).
* Textures are `MultiWork` (not pool textures); `PoolPasses()` excludes nodes; `MpPoolKB` includes `MultiWorkBytes()`. `PassExecutor.cpp` and `InlinePasses.cpp` both run nodes through `RunMultiPassNode`.

## Temporal layout (Stage 08)
* `Texture2DArray g_AuxTime` sits in every head that shares the layer layout (after `g_AuxBackdrop`), is kept alive by `SparkyFxKeep()` and is a DYNAMIC variable (`FxApplyLayout`); `BindFxTextures` puts the placeholder (`FxDummy`) in.
* `SparkySourceUsesAux` counts `sparky:time`, so the time block rides with the aux block: `BindDrawAux` / `ClearDrawAux` bind and clear `d.TmpArr` too (the three bind sites, `usesAux` in `MultiPass.cpp`). `g_TParams.w` is the host's input (`FillAuxConsts`): 0 = no frames, else 112 + first offset; `HasTemporal()` also needs a bound array of 2+ slices.
* The frames are decoder pictures: `WaitProducers` waits for `d.TmpFence`, `SignalConsumers` puts `TmpCross` back to COMMON, and `PrepareTemporal` copies them into the pooled array BEFORE `PrepareChainPasses`. Never keep a decoder surface beyond the frame.
* A draw with `TmpCount > 0` is never kept by the static result cache (`PassExecutor.cpp`).
* Stage 09 front: the `SpFront*` text of `SparkyStd.hlsl` (`@front-begin` .. `@front-end`) is shared by the `dissolvefront` effect and the picture emitter's vertex shader, and `PictureFront.cs` is its C# twin: change all three together (`tests/test_pixel_particles.py`, `--fx-front-test`). The region must stay self contained (own hash, no `Fetch`, no other library function). `tools/gen_sparky_std.py` writes it to `SparkyFront.gen.h`.
* C#: the window is the union over the layer's effects; `LayerDecoder.TrimTemporalWindow` applies the 128 MB cap; the C# and native defaults of `SPARKYEDIT_FX_TEMPORAL_CAP_MB` must stay equal.
* Stage 10 depth mesh: a depth mesh is the layer's own pixel shader on a different VERTEX stage (`kVSDepthGrid`, one float z per vertex in ATTRIB0, grid size in `g_TIn.xy`), so the shared resource layout is untouched. The z values and the cut triangles come from the CPU (`DepthMeshBuilder` / `DepthMeshSource`), never from a texture fetch in the vertex shader. A layer with effects runs them on the FLAT picture first (`PlanInput::DepthGrid` appends a present pass), the grid is drawn from the last texture. Never combine a grid with a transition, a pair role or a padded quad (`GridWanted`, `MarkDepthGrid`).
* Stage 10 kill switch `SPARKYEDIT_FX_DEPTHMESH=off`: read by `Shaders/DepthMeshUse.h` and `DepthMeshSettings.Enabled`; both defaults must stay equal.
* Stage 11 scene transitions (`"mode": "scene"`): flat clips are captured into `PairMS[0/1]` / `PairRT[0/1]` via `SR_SetLastDrawSceneRole` (zero CPU readback), then a 3D block (`SR_BeginSceneBlock` / `SR_EndSceneBlock`) renders lit MSAA `ModelParts` sampling `PairRT[0/1]` dynamically via `SR_SetLastDrawLiveTex` (`g_BaseTex` is `DYNAMIC` on `ModelPso` / `ModelBlendPso` / `ModelMaskPso`). C# templates under `Transitions/Scene/*.cs` are excluded from app compilation (`<Compile Remove="Transitions\**" />`), compiled once in the `SceneTransitionCompiler` sandbox, baked deterministically into `Transition.BakedSceneJson` (saved in `TransitionDto.BakedScene` and tracked in `TransitionData`), and gated by `SPARKYEDIT_FX_SCENE=off`.
