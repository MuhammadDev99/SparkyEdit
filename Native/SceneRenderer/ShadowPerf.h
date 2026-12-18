// ShadowPerf.h: nanosecond time of every phase of the shadow work (and of the frame around it), summed since the renderer was made.
// The host (DiligentRenderer.LogShadowPerformance) reads the totals about once per second through SR_ShadowPerfRead and logs the difference to the
// SparkyLogger group "ShadowPerformance". This file counts NANOSECONDS (nothing lost to rounding); the host PRINTS MICROSECONDS.
//
// THE PHASES FORM A TREE (see PERF_PHASES below: every phase names its parent). A parent contains its children, so the host prints
//     Parent = total
//         Child = ...
//         (unaccounted) = Parent - sum(children)       <- what is still not measured inside that parent
// and you can follow any big number down until nothing vague is left. A parent is NEVER added to its children.
//
// Kinds: CPU phases are wall clock times on the render thread (std::chrono::steady_clock), GPU phases come from timestamp queries (read a few frames late, one sample per
// measured frame, a parent = the sum of the segments below it), INFO phases are counters (not times), FrameCount only counts.
//
// Cost: two steady_clock reads and a few relaxed atomic ops per timer. Nothing allocates, nothing waits.
// "Fine" timers (the ones inside per draw / per band loops) can be switched off with SPARKYEDIT_SHADOW_PERF_DETAIL=0 (then those phases stay at 0 and the parent's
// "(unaccounted)" holds their time). The host prints the measured cost of one timer in the legend: that is the noise floor of every CPU number.
// SPARKYEDIT_SHADOW_PERF_DRAWS=1 adds GPU timestamps around a rotating sample of single draws (the host then logs the slowest draws).
#pragma once
#include <atomic>
#include <algorithm>
#include <chrono>
#include <cmath>
#include <cstdint>
#include <cstdlib>
#include <mutex>
#include <unordered_map>
#include <vector>

namespace SparkyPerf
{
// kind of a phase
enum Kind : int
{
    kCpu     = 0, // CPU wall clock, nanoseconds
    kGpu     = 1, // GPU timestamp segments, nanoseconds
    kInfo    = 2, // a counter, not a time: logged as sum / calls
    kCounter = 3, // only the call count matters
};

// X(Name, Parent, Kind, InCpuShadowSum, "what it is")
//   Parent: the phase that contains it (kNone: a root). InCpuShadowSum: 1 = one of the 18 original leaves that "cpu shadow sum" adds up (kept so old logs stay comparable).
#define PERF_PHASES(X) \
    X(DrawTotal, kNone, kCpu, 0, "SRRenderer::Draw, the whole call (CPU wall time; every CPU phase below is inside it)") \
    X(DrawGuard, DrawTotal, kCpu, 0, "start of Draw: device-lost check + InvalidateState (shared context)") \
    X(DrawWaitProducers, DrawTotal, kCpu, 0, "D3D12 zero copy: Flush + queue Wait for the video decoder fence (WaitProducers)") \
    X(DrawGpuBegin, DrawTotal, kCpu, 0, "GpuBegin + the first GPU timestamp") \
    X(CanvasTotal, DrawTotal, kCpu, 0, "RenderCanvas: recording the whole scene (shadow setup + all passes), CPU") \
    X(CanvasEnsure, CanvasTotal, kCpu, 0, "EnsureCanvas: canvas / depth / MSAA texture check") \
    X(RtShadowTotal, CanvasTotal, kCpu, 0, "RenderRtShadows: all CPU ray traced shadow setup that runs before the scene pass") \
    X(CasterGather, RtShadowTotal, kCpu, 1, "walking the draw list for opaque casters") \
    X(LightSelect, RtShadowTotal, kCpu, 1, "RtSetupFrame: settings check, picking the sun / bulbs, building the diagnostic strings") \
    X(LightDiagStrings, LightSelect, kCpu, 0, "the snprintf / std::string work of the diagnostics in LightSelect (RtDiag)") \
    X(InstanceBuild, RtShadowTotal, kCpu, 1, "RtSetupFrame: casters -> TLAS instances (vector build)") \
    X(TlasHashCheck, RtShadowTotal, kCpu, 1, "RayTracedShadows::Update: which instances are traceable + hashes + the unchanged? test") \
    X(TlasWarpReset, TlasHashCheck, kCpu, 0, "clearing the Used flag of every warped BLAS slot") \
    X(TlasHashInstances, TlasHashCheck, kCpu, 0, "pass 1: HasGeometry + HashInstance (FNV over the matrix) + generation mix, every caster") \
    X(TlasUnchangedCompare, TlasHashCheck, kCpu, 0, "comparing this frame's hashes with the built TLAS hashes (vector ==)") \
    X(TlasEnsure, RtShadowTotal, kCpu, 1, "Update: EnsureTlas (grow / create the TLAS and its buffers; only when the TLAS is rebuilt)") \
    X(TlasInstanceData, RtShadowTotal, kCpu, 1, "Update: filling TLASBuildInstanceData for every instance (only when the TLAS is rebuilt)") \
    X(TlasWarpedBlas, TlasInstanceData, kCpu, 0, "WarpedBlas: the corner pinned BLAS copies (a BLAS build when the pin changed)") \
    X(TlasBuildCall, RtShadowTotal, kCpu, 1, "Update: Ctx->BuildTLAS recording (only when the TLAS is rebuilt)") \
    X(TlasBuildApi, TlasBuildCall, kCpu, 0, "the Ctx_->BuildTLAS call itself") \
    X(RtPostUpdate, RtShadowTotal, kCpu, 1, "RtSetupFrame after Update: bench / diag strings, binding the TLAS") \
    X(RtBenchString, RtPostUpdate, kCpu, 0, "the RtBench string: a loop over all casters + snprintf") \
    X(RtDiagString, RtPostUpdate, kCpu, 0, "the RtDiag strings (snprintf, std::string concatenations, error trail)") \
    X(TlasBind, RtPostUpdate, kCpu, 0, "BindTlasEverywhere (only when the TLAS epoch changed or tracing resumed)") \
    X(RtCtxString, RtShadowTotal, kCpu, 0, "RenderRtShadows: snprintf of the crash log context string (g_ctxBuf)") \
    X(CanvasSetup, CanvasTotal, kCpu, 0, "scene pass setup: SetRenderTargets, clear colour + depth, viewport, scissor") \
    X(LightUpload, CanvasTotal, kCpu, 0, "UpdateLights: the light constant buffer (map + memset + fill)") \
    X(PrepassRecord, CanvasTotal, kCpu, 1, "the depth pre pass draws (recording): DrawMesh of every opaque draw, all runs of the frame") \
    X(PreDmConsts, PrepassRecord, kCpu, 0, "DrawMesh: checks + MeshConsts constant buffer (Map discard, NormalMatrix, fill)") \
    X(PreDmSetPso, PrepassRecord, kCpu, 0, "DrawMesh: pipeline choice + SetPipelineState") \
    X(PreDmMaskBind, PrepassRecord, kCpu, 0, "DrawMesh: g_RtMask variable lookup + Set (colour variant only)") \
    X(PreDmCommit, PrepassRecord, kCpu, 0, "DrawMesh: CommitShaderResources (resource transitions + descriptors)") \
    X(PreDmBuffers, PrepassRecord, kCpu, 0, "DrawMesh: SetVertexBuffers + SetIndexBuffer") \
    X(PreDmDraw, PrepassRecord, kCpu, 0, "DrawMesh: DrawIndexed") \
    X(MaskPassTotal, CanvasTotal, kCpu, 0, "RunMaskPass: the whole CPU shadow mask pass (recording + guarded waits)") \
    X(MaskEnsure, MaskPassTotal, kCpu, 1, "parameter choice + EnsureMask + inverse matrix + history / camera / settings key") \
    X(MaskEnsureCall, MaskEnsure, kCpu, 0, "EnsureMask (resource check; creates textures when the size changed)") \
    X(MaskHistKey, MaskEnsure, kCpu, 0, "camera moved? compare + FNV hash of lights / settings (the changed key)") \
    X(MaskConstants, MaskPassTotal, kCpu, 1, "inverse matrix + constant buffer fill + info counters") \
    X(MaskBacklogWait, MaskPassTotal, kCpu, 1, "unbinding targets + (when guarded) Flush/WaitForIdle for the queued work") \
    X(MaskUnbindTargets, MaskBacklogWait, kCpu, 0, "SetRenderTargets(none): the depth buffer is read next") \
    X(MaskGuardWait, MaskBacklogWait, kCpu, 0, "guarded only: Flush + WaitForIdle + CheckDeviceLost (the CPU waits for ALL queued GPU work)") \
    X(MaskDepthResolve, MaskPassTotal, kCpu, 1, "the depth resolve dispatch (recording)") \
    X(MaskDepthSetup, MaskDepthResolve, kCpu, 0, "SetPipelineState + CommitShaderResources") \
    X(MaskDepthDispatch, MaskDepthResolve, kCpu, 0, "DispatchCompute") \
    X(MaskTrace, MaskPassTotal, kCpu, 1, "the banded trace dispatches (recording + guarded waits)") \
    X(MaskTraceCb, MaskTrace, kCpu, 0, "per band: fillCb (constant buffer Map + fill)") \
    X(MaskTraceCommit, MaskTrace, kCpu, 0, "per band: SetPipelineState + CommitShaderResources") \
    X(MaskTraceDispatch, MaskTrace, kCpu, 0, "per band: DispatchCompute + its GPU timestamp") \
    X(MaskTraceGuardWait, MaskTrace, kCpu, 0, "per band, guarded only: Flush + WaitForIdle + CheckDeviceLost") \
    X(MaskGovernor, MaskPassTotal, kCpu, 1, "the governor bookkeeping") \
    X(MaskDenoise, MaskPassTotal, kCpu, 1, "the two blur dispatches (recording)") \
    X(MaskDenoiseH, MaskDenoise, kCpu, 0, "blur along x: SetPipelineState + Commit + Dispatch") \
    X(MaskDenoiseV, MaskDenoise, kCpu, 0, "blur along y: SetPipelineState + Commit + Dispatch") \
    X(MaskUpsample, MaskPassTotal, kCpu, 1, "the upsample dispatch (scale > 1)") \
    X(MaskRebind, MaskPassTotal, kCpu, 1, "render targets / viewport / scissor back + history bookkeeping") \
    X(MaskRebindTargets, MaskRebind, kCpu, 0, "SetRenderTargets (colour + depth again)") \
    X(MaskRebindViewport, MaskRebind, kCpu, 0, "SetViewports + SetScissorRects") \
    X(ColorDrawRecord, CanvasTotal, kCpu, 0, "the full colour mesh draws (recording): DrawMesh of every opaque / blended draw") \
    X(ColDmConsts, ColorDrawRecord, kCpu, 0, "DrawMesh: checks + MeshConsts constant buffer (Map discard, NormalMatrix, fill)") \
    X(ColDmSetPso, ColorDrawRecord, kCpu, 0, "DrawMesh: pipeline choice + SetPipelineState") \
    X(ColDmMaskBind, ColorDrawRecord, kCpu, 0, "DrawMesh: g_RtMask variable lookup + Set (string lookup in the SRB)") \
    X(ColDmCommit, ColorDrawRecord, kCpu, 0, "DrawMesh: CommitShaderResources (resource transitions + descriptors)") \
    X(ColDmBuffers, ColorDrawRecord, kCpu, 0, "DrawMesh: SetVertexBuffers + SetIndexBuffer") \
    X(ColDmDraw, ColorDrawRecord, kCpu, 0, "DrawMesh: DrawIndexed") \
    X(FlatLayerRecord, CanvasTotal, kCpu, 0, "flat (2D) layer draws: depth clear, constants, commit, draw (recording)") \
    X(BlendedSort, CanvasTotal, kCpu, 0, "sorting the alpha blended parts farthest first (the draws themselves are in ColorDrawRecord)") \
    X(ViewGeoRecord, CanvasTotal, kCpu, 0, "scene view only: DrawGeo (host geometry: gizmos, grid, lights) recording") \
    X(MsaaResolveRecord, CanvasTotal, kCpu, 0, "ResolveTextureSubresource recording (MSAA -> canvas)") \
    X(DrawSignalConsumers, DrawTotal, kCpu, 0, "D3D12 zero copy: transitions + Flush + Signal for the decoder (SignalConsumers)") \
    X(BlitTotal, DrawTotal, kCpu, 0, "Blit: overlay + present (CPU). Mostly the Present call when the GPU is behind") \
    X(BlitClear, BlitTotal, kCpu, 0, "back buffer: SetRenderTargets + ClearRenderTarget") \
    X(BlitDraw, BlitTotal, kCpu, 0, "letterbox maths + viewport + pipeline + commit + the canvas -> window draw") \
    X(OverlayRecord, BlitTotal, kCpu, 0, "DrawOverlay (viewer controls)") \
    X(HudRecord, BlitTotal, kCpu, 0, "DrawHud (scene view toolbar / cards)") \
    X(PresentDeviceCheck, BlitTotal, kCpu, 0, "CheckDeviceLost before Present + the last GPU timestamp") \
    X(PresentCall, BlitTotal, kCpu, 0, "SafePresent: swap chain Present. Blocks here when the GPU / display is the bottleneck (frame pacing)") \
    X(PostPresentCheck, BlitTotal, kCpu, 0, "CheckDeviceLost after Present") \
    X(GpuWaitIdle, BlitTotal, kCpu, 0, "SPARKYEDIT_GPU_WAIT=1 only: Flush + WaitForIdle after the frame") \
    X(DrawGpuEnd, DrawTotal, kCpu, 0, "GpuEnd: FinishFrame + GpuPoll (reading the finished timestamp queries)") \
    X(GpuTimestampRecord, kNone, kCpu, 0, "CPU cost of writing GPU timestamps (EndQuery). OVERLAPS the phases that call it: do not add") \
    X(GpuTlasBuild, kNone, kGpu, 0, "GPU: start of the frame up to the end of the ray tracing setup (TLAS build + any earlier queued work)") \
    X(GpuScenePass, kNone, kGpu, 0, "GPU: the whole scene pass (between the TLAS build and the end of the scene pass)") \
    X(GpuSceneSetup, GpuScenePass, kGpu, 0, "GPU: clear of the canvas / depth + light constants: everything before the first draw") \
    X(GpuClear, GpuSceneSetup, kGpu, 0, "GPU: render target + depth clear") \
    X(GpuLightUpload, GpuSceneSetup, kGpu, 0, "GPU: the light constants upload (UpdateLights)") \
    X(GpuPrepass, GpuScenePass, kGpu, 0, "GPU: the depth pre pass draws (all runs of the frame)") \
    X(GpuMaskDepthResolve, GpuScenePass, kGpu, 0, "GPU: shadow mask depth resolve (includes the depth buffer transition before it)") \
    X(GpuMaskTrace, GpuScenePass, kGpu, 0, "GPU: the ray trace dispatches (all bands)") \
    X(GpuMaskBand00, GpuMaskTrace, kGpu, 0, "GPU: trace band 0 (rows 0/16 .. 1/16 of the traced grid, top to bottom)") \
    X(GpuMaskBand01, GpuMaskTrace, kGpu, 0, "GPU: trace band 1 (rows 1/16 .. 2/16 of the traced grid, top to bottom)") \
    X(GpuMaskBand02, GpuMaskTrace, kGpu, 0, "GPU: trace band 2 (rows 2/16 .. 3/16 of the traced grid, top to bottom)") \
    X(GpuMaskBand03, GpuMaskTrace, kGpu, 0, "GPU: trace band 3 (rows 3/16 .. 4/16 of the traced grid, top to bottom)") \
    X(GpuMaskBand04, GpuMaskTrace, kGpu, 0, "GPU: trace band 4 (rows 4/16 .. 5/16 of the traced grid, top to bottom)") \
    X(GpuMaskBand05, GpuMaskTrace, kGpu, 0, "GPU: trace band 5 (rows 5/16 .. 6/16 of the traced grid, top to bottom)") \
    X(GpuMaskBand06, GpuMaskTrace, kGpu, 0, "GPU: trace band 6 (rows 6/16 .. 7/16 of the traced grid, top to bottom)") \
    X(GpuMaskBand07, GpuMaskTrace, kGpu, 0, "GPU: trace band 7 (rows 7/16 .. 8/16 of the traced grid, top to bottom)") \
    X(GpuMaskBand08, GpuMaskTrace, kGpu, 0, "GPU: trace band 8 (rows 8/16 .. 9/16 of the traced grid, top to bottom)") \
    X(GpuMaskBand09, GpuMaskTrace, kGpu, 0, "GPU: trace band 9 (rows 9/16 .. 10/16 of the traced grid, top to bottom)") \
    X(GpuMaskBand10, GpuMaskTrace, kGpu, 0, "GPU: trace band 10 (rows 10/16 .. 11/16 of the traced grid, top to bottom)") \
    X(GpuMaskBand11, GpuMaskTrace, kGpu, 0, "GPU: trace band 11 (rows 11/16 .. 12/16 of the traced grid, top to bottom)") \
    X(GpuMaskBand12, GpuMaskTrace, kGpu, 0, "GPU: trace band 12 (rows 12/16 .. 13/16 of the traced grid, top to bottom)") \
    X(GpuMaskBand13, GpuMaskTrace, kGpu, 0, "GPU: trace band 13 (rows 13/16 .. 14/16 of the traced grid, top to bottom)") \
    X(GpuMaskBand14, GpuMaskTrace, kGpu, 0, "GPU: trace band 14 (rows 14/16 .. 15/16 of the traced grid, top to bottom)") \
    X(GpuMaskBand15, GpuMaskTrace, kGpu, 0, "GPU: trace band 15 (rows 15/16 .. 16/16 of the traced grid, top to bottom)") \
    X(GpuMaskDenoise, GpuScenePass, kGpu, 0, "GPU: the two blur dispatches") \
    X(GpuMaskDenoiseH, GpuMaskDenoise, kGpu, 0, "GPU: blur along x") \
    X(GpuMaskDenoiseV, GpuMaskDenoise, kGpu, 0, "GPU: blur along y") \
    X(GpuMaskUpsample, GpuScenePass, kGpu, 0, "GPU: the upsample dispatch (scale > 1)") \
    X(GpuColorDraws, GpuScenePass, kGpu, 0, "GPU: the full colour draws: opaque meshes / models (ray query receivers), flat layers, blended parts flushed mid frame") \
    X(GpuColorBlended, GpuScenePass, kGpu, 0, "GPU: the last flush of the alpha blended model parts (water, glass)") \
    X(GpuPrePasses, GpuScenePass, kGpu, 0, "GPU: before the clears: text pre render, particle sort / upload, host Gaussian blur nodes (used to be counted inside GpuClear)") \
    X(GpuMpPasses, GpuScenePass, kGpu, 0, "GPU: multi pass effect chain: every pass of a layer's chain EXCEPT the last one, drawn into pool textures before the canvas pass (Frame/PassExecutor.cpp). The last pass of each layer is drawn in the canvas pass and counted in GpuFlatFx") \
    X(GpuMpPass0, GpuMpPasses, kGpu, 0, "GPU: pass 0 of the layers drawn as passes (summed over the layers of the frame; the EffectPerformance log names the effects)") \
    X(GpuMpPass1, GpuMpPasses, kGpu, 0, "GPU: pass 1") \
    X(GpuMpPass2, GpuMpPasses, kGpu, 0, "GPU: pass 2") \
    X(GpuMpPass3, GpuMpPasses, kGpu, 0, "GPU: pass 3") \
    X(GpuMpPass4, GpuMpPasses, kGpu, 0, "GPU: pass 4") \
    X(GpuMpPass5, GpuMpPasses, kGpu, 0, "GPU: pass 5 AND every pass after it") \
    X(GpuFlatFx, GpuScenePass, kGpu, 0, "GPU: flat layers that carry shader effects (carved out of GpuColorDraws) = the sum of the per layer lines below") \
    X(GpuFlatFx0, GpuFlatFx, kGpu, 0, "GPU: effect layer #0 of the frame, in draw order (the EffectPerformance log says which clip it is)") \
    X(GpuFlatFx1, GpuFlatFx, kGpu, 0, "GPU: effect layer #1 of the frame") \
    X(GpuFlatFx2, GpuFlatFx, kGpu, 0, "GPU: effect layer #2 of the frame") \
    X(GpuFlatFx3, GpuFlatFx, kGpu, 0, "GPU: effect layer #3 of the frame AND every effect layer after it") \
    X(GpuViewGeo, GpuScenePass, kGpu, 0, "GPU: scene view only: the host's own geometry (gizmos, grid, lights)") \
    X(GpuResolve, GpuScenePass, kGpu, 0, "GPU: MSAA resolve into the canvas texture (up to the end of the scene pass)") \
    X(GpuBlit, kNone, kGpu, 0, "GPU: end of the scene pass up to just before Present: canvas -> window, overlay, HUD") \
    X(GpuBlitClear, GpuBlit, kGpu, 0, "GPU: back buffer clear") \
    X(GpuBlitCanvas, GpuBlit, kGpu, 0, "GPU: the canvas -> window draw (letterbox scale)") \
    X(GpuOverlay, GpuBlit, kGpu, 0, "GPU: viewer overlay quads") \
    X(GpuHud, GpuBlit, kGpu, 0, "GPU: HUD pictures") \
    X(GpuBlitTail, GpuBlit, kGpu, 0, "GPU: whatever is left up to the last timestamp (state changes, the pre Present barrier)") \
    X(InfoMaskPixels, kNone, kInfo, 0, "traced grid size: pixels traced per pass (reduced grid = canvas / scale^2)") \
    X(InfoMaskScale, kNone, kInfo, 0, "1 = every pixel, 2 = every 2nd pixel in x and y ...") \
    X(InfoMaskSunRays, kNone, kInfo, 0, "rays per pixel for the sun (0 = no sun this frame)") \
    X(InfoMaskAdaptive, kNone, kInfo, 0, "1 = adaptive sun rays (more rays only where the penumbra needs them)") \
    X(InfoMaskBulbs, kNone, kInfo, 0, "traced bulbs this pass (0..7)") \
    X(InfoMaskBulbRays, kNone, kInfo, 0, "rays per pixel and bulb") \
    X(InfoMaskGovLevel, kNone, kInfo, 0, "governor quality level 0..4 (higher = cheaper)") \
    X(InfoMaskGuarded, kNone, kInfo, 0, "1 = every band was flushed + waited for (timed pass: it stalls the CPU, see MaskTraceGuardWait)") \
    X(InfoMaskBands, kNone, kInfo, 0, "trace dispatches (bands) actually issued") \
    X(InfoMaskCutShort, kNone, kInfo, 0, "1 = the governor cut the trace short (out of budget)") \
    X(InfoMaskCasters, kNone, kInfo, 0, "casters (TLAS instances) in the scene this pass") \
    X(InfoMaskHistUsable, kNone, kInfo, 0, "1 = the temporal history was usable this pass") \
    X(InfoMaskCamMoved, kNone, kInfo, 0, "1 = the camera matrix changed since the previous mask pass") \
    X(InfoMaskChanged, kNone, kInfo, 0, "1 = a light / ray setting changed or the TLAS was rebuilt (history cut, skip off)") \
    X(InfoMaskDirtyBoxes, kNone, kInfo, 0, "local change boxes this pass (0 = nothing moved or everything counts as changed; see InfoMaskChanged)") \
    X(InfoDraws, kNone, kInfo, 0, "draw commands queued this frame (flat layers + meshes)") \
    X(InfoPrepassRuns, kNone, kInfo, 0, "depth pre pass runs this frame (a flat layer between meshes starts a new run)") \
    X(InfoPrepassDraws, kNone, kInfo, 0, "meshes drawn in the depth pre pass (per frame)") \
    X(InfoPrepassTris, kNone, kInfo, 0, "triangles submitted to the depth pre pass (per frame)") \
    X(InfoPrepassPosDraws, kNone, kInfo, 0, "pre pass draws that used the position only depth vertex stream (0 = SPARKYEDIT_RT_DEPTHVS=0 or no part has one)") \
    X(InfoColorDraws, kNone, kInfo, 0, "meshes drawn in the colour pass, opaque + blended (per frame)") \
    X(InfoColorTris, kNone, kInfo, 0, "triangles submitted to the colour pass (per frame)") \
    X(InfoBlendedDraws, kNone, kInfo, 0, "alpha blended parts drawn (included in InfoColorDraws)") \
    X(InfoFlatLayers, kNone, kInfo, 0, "flat (2D) layer draws (per frame)") \
    X(InfoCulledDraws, kNone, kInfo, 0, "mesh draws skipped by frustum culling (per frame)") \
    X(InfoFxLayers, kNone, kInfo, 0, "flat layers drawn with shader effects (per frame)") \
    X(InfoFxCoverPixels, kNone, kInfo, 0, "canvas pixels covered by the quads of the effect layers (per frame, approximate: |det| of the layer's transform x canvas pixels / 4; overlap counts twice)") \
    X(InfoMpLayers, kNone, kInfo, 0, "layers drawn as passes by the multi pass effect chain: two or more passes, or one pass of a padded picture (per frame)") \
    X(InfoMpTexPasses, kNone, kInfo, 0, "passes drawn into pool textures by the multi pass effect chain (per frame; the last pass of every layer is not counted: it goes onto the canvas)") \
    X(InfoMpPixels, kNone, kInfo, 0, "pixels written by those texture passes (per frame)") \
    X(InfoMpPoolKB, kNone, kInfo, 0, "memory of the effect pass pool at the end of the pass stage, in KiB (RGBA16F; per frame)") \
    X(InfoMpScaled, kNone, kInfo, 0, "layers drawn as passes whose pass textures are smaller than the layer's own picture (the size policy, per frame)") \
    X(InfoMpDegraded, kNone, kInfo, 0, "layers whose pass size was lowered further to keep the pass pool inside SPARKYEDIT_FX_POOL_MB (preview only, per frame)") \
    X(InfoMpOverBudget, kNone, kInfo, 0, "1 = the pass textures of this frame do not fit SPARKYEDIT_FX_POOL_MB and could not be reduced (export, or every layer already at the smallest size)") \
    X(InfoMpBudgetKB, kNone, kInfo, 0, "the pass pool budget SPARKYEDIT_FX_POOL_MB, in KiB") \
    X(InfoMpPadded, kNone, kInfo, 0, "layers drawn as passes that have room around the picture (a pad effect: Glow, Motion Blur, Auto Motion Blur; their pass textures and quad cover picture + room; per frame)") \
    X(InfoMpCacheHits, kNone, kInfo, 0, "layers whose passes before the last one came from the static result cache: no texture pass ran for them (Stage 9, per frame)") \
    X(InfoMpCacheMisses, kNone, kInfo, 0, "layers whose passes ran and whose result was kept for the next frame (Stage 9, per frame)") \
    X(InfoMpCacheSaved, kNone, kInfo, 0, "texture passes the cache hits did not have to run (Stage 9, per frame)") \
    X(InfoMpCacheKB, kNone, kInfo, 0, "memory the static result cache keeps, in KiB (inside the pass pool; per frame)") \
    X(InfoGovLevel, kNone, kInfo, 0, "preview governor step: 0 = x1.0, 1 = x0.75, 2 = x0.5 of the pass resolution (Stage 9, per frame)") \
    X(InfoTlasRebuilt, kNone, kInfo, 0, "1 = the TLAS was rebuilt this frame") \
    X(InfoTlasInstances, kNone, kInfo, 0, "instances in the TLAS") \
    X(InfoCanvasPixels, kNone, kInfo, 0, "canvas pixels (RtW x RtH)") \
    X(InfoMsaa, kNone, kInfo, 0, "MSAA sample count of the canvas") \
    X(FrameCount, kNone, kCounter, 0, "frames whose scene pass ran")

enum Phase : int
{
    kNone = -1, // Lap: no phase running (a callee times itself) / a root in the tree
#define PERF_ENUM(id, parent, kind, sum, desc) id,
    PERF_PHASES(PERF_ENUM)
#undef PERF_ENUM
    PhaseCount
};

inline const char* PhaseName(int p)
{
    static const char* const k[PhaseCount] = {
#define PERF_NAME(id, parent, kind, sum, desc) #id,
        PERF_PHASES(PERF_NAME)
#undef PERF_NAME
    };
    return p >= 0 && p < PhaseCount ? k[p] : "";
}
inline const char* PhaseDesc(int p)
{
    static const char* const k[PhaseCount] = {
#define PERF_DESC(id, parent, kind, sum, desc) desc,
        PERF_PHASES(PERF_DESC)
#undef PERF_DESC
    };
    return p >= 0 && p < PhaseCount ? k[p] : "";
}
inline int PhaseParent(int p)
{
    static const int k[PhaseCount] = {
#define PERF_PAR(id, parent, kind, sum, desc) (int)(parent),
        PERF_PHASES(PERF_PAR)
#undef PERF_PAR
    };
    return p >= 0 && p < PhaseCount ? k[p] : (int)kNone;
}
inline int PhaseKind(int p)
{
    static const int k[PhaseCount] = {
#define PERF_KIND(id, parent, kind, sum, desc) (int)(kind),
        PERF_PHASES(PERF_KIND)
#undef PERF_KIND
    };
    return p >= 0 && p < PhaseCount ? k[p] : (int)kCounter;
}
inline int PhaseInCpuSum(int p)
{
    static const int k[PhaseCount] = {
#define PERF_SUM(id, parent, kind, sum, desc) (int)(sum),
        PERF_PHASES(PERF_SUM)
#undef PERF_SUM
    };
    return p >= 0 && p < PhaseCount ? k[p] : 0;
}

// ---- cost CATEGORY of a phase (the [ShadowCost] block of the host log) ----
//   kCatScene           work the frame needs with shadows off as well.
//   kCatShadowExclusive work that only exists because of shadows (does not run when shadows are off). Its sum is the DIRECT cost.
//   kCatShadowShared    a phase that holds shadow work AND unrelated work (GpuTlasBuild = "frame start up to the end of the RT setup"): reported as a delta against the Off baseline.
// A phase without a tag of its own takes the category of its nearest tagged ancestor (so the 6 DrawMesh phases of the pre pass are ShadowExclusive through PrepassRecord).
enum Category : int
{
    kCatScene           = 0,
    kCatShadowExclusive = 1,
    kCatShadowShared    = 2,
};

// The three shadow states the renderer can be in (SRRenderer::CostState). The host's A/B mode cycles through them; per state accumulators below keep the GPU phases apart.
enum CostStateId : int
{
    kStateOff         = 0, // nothing shadow related runs: no caster gather, no TLAS, no light select, no pre pass, no mask pass, no ray queries in the colour shaders
    kStatePrepassOnly = 1, // the depth pre pass runs (early Z for the colour pass), nothing else
    kStateFull        = 2, // everything (what the user normally has with shadows on)
    kStateCount       = 3,
};

inline int PhaseCategory(int p)
{
    for (int q = p; q >= 0 && q < PhaseCount; q = PhaseParent(q))
    {
        switch (q)
        {
        case RtShadowTotal:
        case PrepassRecord:
        case MaskPassTotal:
        case GpuPrepass:
        case GpuMaskDepthResolve:
        case GpuMaskTrace:
        case GpuMaskDenoise:
        case GpuMaskUpsample:
            return kCatShadowExclusive;
        case GpuTlasBuild:
            return kCatShadowShared;
        default:
            break;
        }
    }
    return kCatScene;
}

// ---- the per draw GPU profile (SPARKYEDIT_SHADOW_PERF_DRAWS=1): GPU time of individual draws, a rotating sample of the frame's draws ----
// aux word: bits 0..26 mesh id + 1, bit 27 pass (0 depth pre pass, 1 colour), bits 28..31 class (0 built-in mesh, 1 model part, 2 cut out model part), bits 32..63 triangles
inline uint64_t DrawAux(int mesh, int pass, int cls, uint32_t tris)
{
    return ((uint64_t)tris << 32) | ((uint64_t)(cls & 15) << 28) | ((uint64_t)(pass & 1) << 27) | ((uint64_t)(uint32_t)(mesh + 1) & 0x7FFFFFFull);
}
struct DrawStat
{
    uint64_t Ns = 0, Calls = 0, Max = 0;
    uint32_t Tris = 0;
    int      Mesh = -1, Pass = 0, Cls = 0;
};
struct DrawTable
{
    std::mutex                              Mu;
    std::unordered_map<uint64_t, DrawStat> Map;
    void Add(uint64_t aux, uint64_t ns)
    {
        if (aux == 0)
            return;
        std::lock_guard<std::mutex> g(Mu);
        DrawStat& s = Map[aux & 0xFFFFFFFFull]; // mesh + pass + class (the triangle count follows the mesh)
        if (s.Calls == 0)
        {
            s.Mesh = (int)(aux & 0x7FFFFFFull) - 1;
            s.Pass = (int)((aux >> 27) & 1);
            s.Cls  = (int)((aux >> 28) & 15);
            s.Tris = (uint32_t)(aux >> 32);
        }
        s.Ns += ns;
        ++s.Calls;
        s.Max = std::max(s.Max, ns);
    }
    // the slowest topN draws (by average GPU time per sample); empties the table (a window per call)
    int TakeTop(int topN, DrawStat* out)
    {
        std::vector<DrawStat> v;
        {
            std::lock_guard<std::mutex> g(Mu);
            v.reserve(Map.size());
            for (auto& kv : Map)
                v.push_back(kv.second);
            Map.clear();
        }
        std::sort(v.begin(), v.end(), [](const DrawStat& a, const DrawStat& b) { return (double)a.Ns / (double)std::max<uint64_t>(a.Calls, 1) > (double)b.Ns / (double)std::max<uint64_t>(b.Calls, 1); });
        const int n = std::min<int>(topN, (int)v.size());
        for (int i = 0; i < n; ++i)
            out[i] = v[(size_t)i];
        return n;
    }
};

// Histogram of the GPU samples (one per measured frame and phase), 4 buckets per octave (a bucket is ~19% wide): bucket 0 = under 1 us, bucket b >= 1 starts at 1 us * 2^((b-1)/4).
// Min / median / p99 of the host log come from it, so a spike of 4-6 ms between 2.85 ms averages is visible.
constexpr int kHistBuckets = 128;
inline int HistBucket(uint64_t ns)
{
    if (ns < 1000)
        return 0;
    const int b = 1 + (int)(std::log2((double)ns / 1000.0) * 4.0);
    return b < kHistBuckets ? b : kHistBuckets - 1;
}
inline double HistBucketLowNs(int b) { return b <= 0 ? 0.0 : 1000.0 * std::exp2((double)(b - 1) / 4.0); }

struct Accum
{
    std::atomic<uint64_t> Ns[PhaseCount];
    std::atomic<uint64_t> Calls[PhaseCount];
    std::atomic<uint64_t> Max[PhaseCount]; // the biggest single sample since the host last read (SR_ShadowPerfReadMax resets it)
    // GPU phases again, split by the shadow state the frame was recorded in (CostStateId). Only settled frames are added (SRRenderer::kCostSettleFrames after a state change).
    std::atomic<uint64_t> SNs[kStateCount][PhaseCount];
    std::atomic<uint64_t> SCalls[kStateCount][PhaseCount];
    std::atomic<uint64_t> SMax[kStateCount][PhaseCount]; // reset by SR_ShadowPerfReadState
    std::atomic<uint32_t> Hist[kStateCount][PhaseCount][kHistBuckets];
    DrawTable             DrawProf;
    Accum()
    {
        for (int i = 0; i < PhaseCount; ++i)
        {
            Ns[i].store(0, std::memory_order_relaxed);
            Calls[i].store(0, std::memory_order_relaxed);
            Max[i].store(0, std::memory_order_relaxed);
            for (int s = 0; s < kStateCount; ++s)
            {
                SNs[s][i].store(0, std::memory_order_relaxed);
                SCalls[s][i].store(0, std::memory_order_relaxed);
                SMax[s][i].store(0, std::memory_order_relaxed);
                for (int b = 0; b < kHistBuckets; ++b)
                    Hist[s][i][b].store(0, std::memory_order_relaxed);
            }
        }
    }
    // one GPU sample of phase p in shadow state `state` (GpuPoll)
    void AddState(int state, int p, uint64_t ns)
    {
        if (p < 0 || p >= PhaseCount || state < 0 || state >= kStateCount)
            return;
        SNs[state][p].fetch_add(ns, std::memory_order_relaxed);
        SCalls[state][p].fetch_add(1, std::memory_order_relaxed);
        Hist[state][p][HistBucket(ns)].fetch_add(1, std::memory_order_relaxed);
        uint64_t cur = SMax[state][p].load(std::memory_order_relaxed);
        while (ns > cur && !SMax[state][p].compare_exchange_weak(cur, ns, std::memory_order_relaxed))
        {
        }
    }
    void Add(int p, uint64_t ns)
    {
        if (p < 0 || p >= PhaseCount)
            return;
        Ns[p].fetch_add(ns, std::memory_order_relaxed);
        Calls[p].fetch_add(1, std::memory_order_relaxed);
        uint64_t cur = Max[p].load(std::memory_order_relaxed);
        while (ns > cur && !Max[p].compare_exchange_weak(cur, ns, std::memory_order_relaxed))
        {
        }
    }
};

// The accumulator timers add to: set for the duration of SRRenderer::Draw (one renderer at a time per thread).
inline Accum*& Current()
{
    static thread_local Accum* a = nullptr;
    return a;
}

struct Bind
{
    Accum* Prev;
    explicit Bind(Accum* a) : Prev(Current()) { Current() = a; }
    ~Bind() { Current() = Prev; }
    Bind(const Bind&) = delete;
    Bind& operator=(const Bind&) = delete;
};

inline uint64_t NowNs()
{
    return (uint64_t)std::chrono::duration_cast<std::chrono::nanoseconds>(std::chrono::steady_clock::now().time_since_epoch()).count();
}

// SPARKYEDIT_SHADOW_PERF_DETAIL=0 switches the FINE timers (per draw / per band: FineScoped / FineLap) off. Default on.
inline bool DetailOn()
{
    static const bool on = [] {
#ifdef _WIN32
        char   buf[16] = {};
        size_t n       = 0;
        if (getenv_s(&n, buf, sizeof(buf), "SPARKYEDIT_SHADOW_PERF_DETAIL") != 0 || n == 0)
            return true;
        return std::atoi(buf) != 0;
#else
        const char* v = std::getenv("SPARKYEDIT_SHADOW_PERF_DETAIL");
        return (!v || !*v) ? true : (std::atoi(v) != 0);
#endif
    }();
    return on;
}

// One phase for the life of the scope (Stop() ends it early).
struct Scoped
{
    int      P;
    uint64_t T0;
    explicit Scoped(int p) : P(p), T0(NowNs()) {}
    void Stop()
    {
        if (P >= 0)
            if (Accum* a = Current())
                a->Add(P, NowNs() - T0);
        P = kNone;
    }
    ~Scoped() { Stop(); }
    Scoped(const Scoped&) = delete;
    Scoped& operator=(const Scoped&) = delete;
};

// The same, but only when the fine timers are on (no clock read at all when they are off).
struct FineScoped
{
    int      P;
    uint64_t T0;
    explicit FineScoped(int p) : P(DetailOn() ? p : (int)kNone), T0(P >= 0 ? NowNs() : 0) {}
    void Stop()
    {
        if (P >= 0)
            if (Accum* a = Current())
                a->Add(P, NowNs() - T0);
        P = kNone;
    }
    ~FineScoped() { Stop(); }
    FineScoped(const FineScoped&) = delete;
    FineScoped& operator=(const FineScoped&) = delete;
};

// A chain of phases in one function: To(next) ends the running phase and starts the next one (kNone = no phase running); the destructor ends the last one,
// so an early return is timed correctly.
struct Lap
{
    int      P;
    uint64_t T0;
    explicit Lap(int first) : P(first), T0(NowNs()) {}
    void To(int next)
    {
        const uint64_t now = NowNs();
        if (P != kNone)
            if (Accum* a = Current())
                a->Add(P, now - T0);
        P  = next;
        T0 = now;
    }
    ~Lap() { To(kNone); }
    Lap(const Lap&) = delete;
    Lap& operator=(const Lap&) = delete;
};

// A Lap that is only active when the fine timers are on.
struct FineLap
{
    bool     On;
    int      P;
    uint64_t T0;
    explicit FineLap(int first) : On(DetailOn()), P(On ? first : (int)kNone), T0(On ? NowNs() : 0) {}
    void To(int next)
    {
        if (!On)
            return;
        const uint64_t now = NowNs();
        if (P != kNone)
            if (Accum* a = Current())
                a->Add(P, now - T0);
        P  = next;
        T0 = now;
    }
    ~FineLap() { To(kNone); }
    FineLap(const FineLap&) = delete;
    FineLap& operator=(const FineLap&) = delete;
};

// What one Scoped timer costs on this machine, in nanoseconds (measured once, ~1 ms). It is the noise floor of every CPU number: a phase that is called n times carries about n x this much.
inline double TimerCostNs()
{
    static const double v = [] {
        Accum* acc = new Accum();
        double r   = 0.0;
        {
            Bind           b(acc);
            const int      N  = 20000;
            const uint64_t t0 = NowNs();
            for (int i = 0; i < N; ++i)
            {
                Scoped s(CasterGather);
            }
            r = (double)(NowNs() - t0) / (double)N;
        }
        delete acc;
        return r;
    }();
    return v;
}
} // namespace SparkyPerf
