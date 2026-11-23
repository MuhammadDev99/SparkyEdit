# Stage 10 Report: Depth mesh (true 2.5D footage)

- **Date:** 2026-11-22
- **Commit / branch:** none (changed-files archive on top of `SparkyEdit_source (10)` + Stage 01 to 09)
- **GPU / driver:** not measured (no GPU, no .NET SDK, no shader compiler, no CMake build in the authoring environment)
- **Status:** `PARTIAL` (written and statically checked; nothing was compiled, no HLSL was compiled, nothing was rendered)

## Integration plan (read before coding)
A 3D-switched video / image clip is a flat quad drawn by the layer pipeline (`PsoDepth`, vertex shader `kVS`, six vertices from `SV_VertexID`). The plan suggested reusing the mesh / model pipelines and sampling the depth texture in the vertex shader. Both were rejected:
* The mesh pipelines have their own pixel shader, SRB, lighting and no YUV / zero copy picture path; the layer's pictures (decoder NV12, effects, MSAA, DOF) would have to be rebuilt there.
* A vertex texture fetch needs the depth SRV in the VERTEX stage of the layer layout shared by every layer / effect / transition / blur pipeline (Stage 05 warned: only one layout change in the plan). Not safe to do without a build.

**Chosen:** the layer's own pixel shader + a new vertex shader `kVSDepthGrid` (same cbuffer, same outputs) with ONE vertex stream (a float z). The z values are computed on the CPU from the cached depth (`DepthMeshBuilder`, `DepthMeshSource`): stills via Skia, video via the decoder's luma reader on the depth video (own owner id). The CPU also cuts the stretched triangles and sends the surviving index list. The resource layout is unchanged. Effects on the clip run on the flat picture first: `PlanInput::DepthGrid` appends the "present" pass, the grid is drawn from the last texture.

## What changed
- Native: `Shaders/LayerShaders.h` (`kVSDepthGrid`), `Shaders/DepthMeshUse.h` (new, kill switch), `Frame/DepthGrid.cpp` (new: `GridWanted`, `DrawDepthGrid`), `Pipelines/LayerPipeline.cpp` (`PsoDepthGrid`), `Frame/RenderCanvas.cpp` (swap pipeline, grid size in `g_TIn.xy`, draw with flat fallback, log line `G draw=..`), `Frame/PassExecutor.cpp`, `Frame/ChainPlanner.h/.cpp`, `Internal/Types.h`, `Internal/RendererContext.h`, `Api/Layers.cpp` + `SceneRenderer.h` (`SR_DepthGridSupported`, `SR_SetLastDrawDepthGrid`), `Api/FrameApi.cpp`, `CMakeLists.txt`.
- C#: `SceneComposition/DepthMeshBuilder.cs` (new: `DepthMeshSettings`, `DepthMeshGrid`, builder), `FrameScheduling/DepthMeshSource.cs` (new), `RenderScene.cs` (`RenderLayer.DepthMesh`), `SceneBuilder.cs` (`DepthMeshOf`), `LayerDecoder.cs`, `IPreviewRenderer.cs` (`RenderItem.DepthGrid`), `DiligentRenderer.cs` (`[DllImport]`s, probe, `MarkDepthGrid`), `Effects.cs` (Transform parameters `depthMesh`, `depthStrength`, `depthFocus`, `meshResolution`, `edgeFill`, `edgeCut`, `depthSmoothing`; old projects unaffected, they are key / value pairs).
- Scripting: `ClipHandle.SetDepthMesh(strength, resolution, cut, edgeCut, smoothing)`, `Sparky.Recipes.Parallax(clip, seconds, move, strength)` (`dollyIn | orbit | craneUp`, one undo step), `ScriptGuide.cs`.
- Tests / docs: `tests/test_depth_mesh.py` (new, 20 checks), `docs/writing-effects.md`, `docs/ai/INVARIANTS.md`, regenerated `docs/ai/generated/*`.
- Kill switch: `SPARKYEDIT_FX_DEPTHMESH=off`.

## Tests run
| Check | Command | Result |
|---|---|---|
| Stage 10 static + numeric | `python tests/test_depth_mesh.py` | all passed (20) |
| Earlier tests | `test_sparky_std`, `test_depth_matte`, `test_pixel_particles`, `test_temporal` | all passed (`test_pixel_particles` had one scope-count check updated for the second recipe) |
| Index | `python tools/gen_ai_index.py --check` | up to date |
| Native build | `python BuildDlls.py --only renderer` | **(unverified)** not run |
| C# build | `python run.py --no-run` | **(unverified)** not run |
| Compile test / golden / bench | `--fx-compile-test`, `--fx-golden`, `--fx-bench` | **(unverified)** (Stage 00 harness was never built) |

## Acceptance checklist
- [ ] Existing 3D clips render identically: by construction (no grid queued = the quad path is the old code; the new Transform keys default to off). Not measured.
- [ ] `portrait` dolly-in with parallax, no rubber sheet at silhouettes: not rendered.
- [ ] DOF blurs the displaced background; sun shadows from the displaced subject: **(unverified)**. DOF reads the canvas depth buffer, which the grid writes. The shadow mask / ray tracer sees only meshes and models, NOT this grid, so the displaced clip will probably NOT cast or receive sun shadows. A follow-up.
- [ ] 256-cell grid < 0.3 ms: not measured. The CPU read of a depth video frame (full luma plane) per frame is the likely cost, not the GPU draw.

## Not done / deviations
- `edgeFeather` (soft alpha along a depth jump): no per-vertex alpha path in this design. Cut mode only.
- Depth is the existing 8 bit gray media (no 16 bit, Stage 05 follow up); the builder averages a few taps per vertex to hide the steps.
- Smoothing averages the depth frames BEFORE the current one on the CPU (not the Stage 08 GPU ring).
- Half resolution only while an Effect Controls value is dragged (`scrub != null`), not while the playhead is scrubbed.
- Sample project in `Dev/` and MCP catalog / creator guide text: not written (a clip option, not an effect; the script guide has it).
- Layers with a pad effect (`PadModel`) keep the flat quad (the grid would not fit the bigger quad).

## Risks to check first on the first real build
1. Everything is uncompiled. `PsoDepthGrid` uses `LayoutElement{0, 0, 1, VT_FLOAT32, False}` with HLSL `float z : ATTRIB0`: Diligent maps `ATTRIB0` by input index, as the mesh pipeline does.
2. `GridWanted` is also called from `PassExecutor` before `PsoDepth` is checked in the same way as `depthQuad`: confirm plans with effects end in a present pass (`plan=` line ends with `-`) and the log shows `G draw=.. state=mesh`.
3. After a failed grid draw the flat quad is drawn with the grid's vertex buffer still bound: harmless for `SV_VertexID` quads but check the debug layer.
4. `Parallax` camera signs (Position Z, Rotation) are guesses about the camera clip's conventions: if the dolly goes backwards, negate. **(unverified)**
5. Video depth is read on the decode thread with `TryReadLuma` for the full plane each new frame: watch decode time on 4K depth.
6. The depth video luma is limited range; `ReadLuma` stretches 16..235 to 0..255.
