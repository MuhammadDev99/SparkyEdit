#pragma once
// SceneRenderer.dll: composites decoded video layers (BGRA / NV12 / I420) and real 3D meshes (cube, sphere) on Diligent Engine (D3D11 or D3D12).
// Two passes: (1) layers are composited into an offscreen texture of exactly the project's resolution (MSAA + depth buffer), (2) that texture is
// scaled into the letterboxed window (nearest neighbour when enlarging, linear when shrinking). World space: Y up, canvas CanvasWorldHeight tall and
// centred on the origin.
//   * Flat layers (video / images) are quads in painter's order, straight-alpha blending, no depth test (they are "2D layers").
//   * Meshes are lit (ambient + up to kMaxLights directional / point lights, Blinn-Phong) and depth-tested against each other. The depth buffer is
//     cleared whenever a flat layer is drawn, so a flat layer above a mesh in the timeline still covers it and a mesh above a flat layer still covers it.
//   * Shadows (SR_SetShadows) are ONLY ray traced (RtShadows.cpp, inline ray queries on D3D12 / DXR 1.1): the Sun and every bulb that may cast. There is no shadow map of any kind
//     and no fallback to one: where ray tracing is not available (Direct3D 11, a GPU without DXR 1.1, SPARKYEDIT_RT_SHADOWS=0) nothing casts a shadow.
//   * Camera: orthographic, or a perspective camera on +Z (SR_SetCamera). Flat layers already have the perspective folded into their matrix by the
//     C# side; meshes get a plain world matrix and the same fold is applied here, so both see the very same camera.

//
// ---------------------------------------------------------------- RendererContext.h
// THE shared context of the renderer: struct SRRenderer, the opaque handle behind every SR_* call. The code is split into modules (folders
// Pipelines/ Frame/ Shadows/ Diagnostics/ Api/), and every module works on this one context. The rules that keep the coupling tidy:
//   1. All state of a renderer lives in this struct and nowhere else. Process wide state (shared by every window) is in Globals.h.
//   2. No logic here beyond tiny inline helpers. Every method declaration says which module implements it ("// -> File.cpp").
//   3. A module includes this header (plus the Shaders/*.h it compiles) and nothing else. Modules never include each other.
//   4. Include order: Common.h -> Types.h / Globals.h / CrashLog.h -> RendererContext.h -> the modules. Shaders/*.h depend on nothing.
//
// Module map (methods of SRRenderer; Api/*.cpp holds the SR_* exports in the order of SceneRenderer.h):
//   Api/D3D12Api.cpp                    WaitProducers, SignalConsumers
//   Diagnostics/GpuTiming.cpp           GpuInit, GpuBegin, GpuMark, GpuSub, GpuEnd, GpuPoll
//   Frame/Canvas.cpp                    EnsureCanvas, CreateBackground
//   Frame/DepthOfField.cpp              EnsureDofPipelines, EnsureDofTargets, ApplyDepthOfField
//   Frame/SkyWeather.cpp                EnsureSkyPipelines, EnsureWeatherTargets, UploadSky, DrawSkyBackdrop, ApplyWeather
//   Frame/DrawMesh.cpp                  DrawMesh
//   Frame/LayerSlots.cpp                EnsureCb, EnsureSlot
//   Frame/EffectTextures.cpp            FxApplyLayout, CreateLayerSrb, BindFxTextures, RebindFxTextures, SR_SetEffectTextureSet + SR_SetEffectTextureSetEx (the image sets of effects and transitions)
//   Frame/MultiPass.cpp                 Stage 06: RunMultiPassNode, TrimMultiWorks, MultiWorkBytes (a multi pass effect as a node of the pass chain)
//   Frame/GaussianBlur.cpp              EnsureBlurWork, BlurResultSrbFor, BlurPicture, RunHostBlurPass (the Gaussian Blur as a node of the pass chain)
//   Frame/PassExecutor.cpp              PrepareChainPasses, AcquirePoolTex, PoolSrb, FxClassOf (the effect passes)
//   Pipelines/BlurPipeline.cpp          EnsureBlurPipelines
//   Frame/Lighting.cpp                  UpdateLights
//   Frame/Overlay.cpp                   DrawOverlay, DrawGeo, DrawHud
//   Frame/Present.cpp                   Blit, CheckDeviceLost, Draw
//   Frame/RenderCanvas.cpp              RenderCanvas
//   Pipelines/BlitOverlayPipelines.cpp  CreateBlitPipelines, CreateOverlayPipeline
//   Pipelines/LayerPipeline.cpp         CreatePipeline, PickSampleCount
//   Pipelines/MeshPipeline.cpp          CreateMeshPipeline, CreateMeshes
//   Pipelines/ModelPipeline.cpp         CreateModelPipeline
//   Pipelines/ViewPipelines.cpp         CreateViewPipelines
//   Shadows/MaskPass.cpp                RunMaskPass
//   Shadows/MaskPipelines.cpp           MaskParams, MaskModeOn, CreateMaskPipelines, ReleaseMask, EnsureMask
//   Shadows/RtBinding.cpp               ProbeRtShaders, BindTlas, BindTlasEverywhere
//   Shadows/RtFrame.cpp                 RenderRtShadows, RtSetupFrame

#include "Internal/Common.h"
#include "Internal/Types.h"
#include "Internal/Globals.h"
#include "Internal/CrashLog.h"
#include "Frame/ChainPlanner.h" // FxClass (the multi pass planner, Stage 1)
#include <condition_variable>
#include <mutex>
#include <thread>
#ifdef _WIN32
#    include <dxgi1_4.h>
#    include "Graphics/GraphicsEngineD3D12/interface/SwapChainD3D12.h"
#endif

// The dynamic variables g_FxTex0..7 of the layer layout: set on the resource layout of EVERY pipeline that shares it (the layer, effect, transition and blur pipelines). -> Frame/EffectTextures.cpp
void FxApplyLayout(PipelineResourceLayoutDesc& layout);

// Selects the configured Vulkan adapter index (SPARKYEDIT_VK_PCI_SLOT), or DEFAULT_ADAPTER_ID. -> Api/VkAdapterLookup.cpp
uint32_t SparkySelectVulkanAdapterId();

// Finds libdxcompiler.so next to libSceneRenderer.so (or /usr/lib/dxc) for SM 6.5 / ray-query shader compilation. -> Api/VkAdapterLookup.cpp
const char* SparkyFindDxCompilerPath();

struct SRRenderer
{
    // ================================================================ DEVICE, SWAP CHAIN, FLAT LAYERS: the layer pipeline, the slots and the queued draws
    RefCntAutoPtr<IRenderDevice>   Device;
    RefCntAutoPtr<IDeviceContext>  Ctx;
    RefCntAutoPtr<ISwapChain>      Swap;
    // The part of the swap chain that is on screen (its top-left corner), 0 = all of it. Linux: the window the swap chain presents into is
    // OVERSIZED and clipped by its parent (see LinuxRenderChild.cs), so a panel resize changes only this, never the swap chain. SR_SetOutputSize.
    Uint32 OutW = 0, OutH = 0;
    struct OutputDesc { Uint32 Width, Height; };
    OutputDesc OutputSize() const
    {
        const SwapChainDesc& d = Swap->GetDesc();
        return {OutW ? std::min<Uint32>(OutW, d.Width) : d.Width, OutH ? std::min<Uint32>(OutH, d.Height) : d.Height};
    }
    RefCntAutoPtr<IPipelineState>  Pso;
    RefCntAutoPtr<IPipelineState>  PsoDirect;  // 1x MSAA, no-depth flat layer pipeline for direct-to-swapchain 2D frames
    RefCntAutoPtr<IPipelineState>  PsoDepth;   // the same layer pipeline, depth tested + written: a picture that lives in the 3D scene intersects the meshes
    RefCntAutoPtr<IPipelineState>  PsoDepthSoft; // depth tested but NOT written: pictures with soft alpha edges (particles), see DrawCmd::SoftDepth
    RefCntAutoPtr<IPipelineState>  PsoDepthGrid; // Stage 10: PsoDepth with the grid vertex shader (kVSDepthGrid, one float z per vertex): a depth mesh. Null = none: the flat quad is drawn

    // ---- Stage 10: depth mesh (Frame/DepthGrid.cpp) ----
    std::vector<SRDepthGrid>       FrameGrids;            // SR_SetLastDrawDepthGrid copies each queued grid here (DrawCmd::GridIndex)
    std::vector<SceneBlockLights>  FrameSceneLights;      // Stage 11: studio lighting rigs queued by SR_BeginSceneBlock (DrawCmd::SceneLightsIndex)
    bool                           SceneBlockActive = false;
    float                          SceneBlockEye[4] = {}; // xyz = eye, w = 1 (perspective) inside a scene transition block
    int                            SceneRoleMask    = 0;  // bit 0 = PairRT[0] captured this frame, bit 1 = PairRT[1] captured this frame
    RefCntAutoPtr<IBuffer>         GridVb;                // dynamic: the z stream of the grid being drawn
    RefCntAutoPtr<IBuffer>         GridIb;                // dynamic: the index list of a CUT grid
    RefCntAutoPtr<IBuffer>         GridStaticIb;          // immutable: every cell as two triangles, per grid size
    Uint64                         GridVbBytes = 0, GridIbBytes = 0;
    int                            GridStaticCols = 0, GridStaticRows = 0;
    uint64_t                       GridDraws = 0, GridCutDraws = 0, GridTriangles = 0; // this frame
    bool GridWanted(const DrawCmd& d) const;  // -> Frame/DepthGrid.cpp
    bool DrawDepthGrid(const DrawCmd& d);     // -> Frame/DepthGrid.cpp (false = nothing drawn: the caller draws the flat quad)
    RefCntAutoPtr<ITexture>        Dummy; // 1x1 R8, bound to the texture slots a layout does not use

    // ---- Effect image sets: the "textures" of shader effects (Frame/EffectTextures.cpp) ----
    // kFxTexSets texture ARRAYS (one slice per image) the host uploads once with SR_SetEffectTextureSet. The effect HLSL sees them as g_FxTex0..7. The variables are dynamic and part of the layer layout
    // (FxApplyLayout), so EVERY binding of that layout is made with CreateLayerSrb (never Pso->CreateShaderResourceBinding): it binds the current sets and remembers the binding for RebindFxTextures.
    static constexpr int kFxTexSets = 8; // Stage 04: was 4. Slots are global (named at parse time, EffectImageSets.Claim): the most DIFFERENT sets alive at once; ONE effect or transition may name up to 4
    RefCntAutoPtr<ITexture>                                FxDummy;            // 1x1x1 R8 array: bound to every set that holds no images
    RefCntAutoPtr<ITexture>                                FxTex[kFxTexSets];
    std::vector<RefCntAutoPtr<IShaderResourceBinding>>     FxSrbs;             // every binding made by CreateLayerSrb. Held strongly (RefCntWeakPtr needs engine code SceneRenderer.dll does not link); an entry nobody else holds any more is dropped (FxPruneSrbs)
    size_t                                                 FxSrbsCompactAt = 64;
    void FxPruneSrbs();                                                        // -> Frame/EffectTextures.cpp
    bool EnsureFxDummy();                                                      // -> Frame/EffectTextures.cpp
    void BindFxTextures(IShaderResourceBinding* srb);                          // -> Frame/EffectTextures.cpp: the current sets (or the placeholder) into one binding
    void RebindFxTextures();                                                   // -> Frame/EffectTextures.cpp: ... into every binding that is alive
    void CreateLayerSrb(IPipelineState* pso, RefCntAutoPtr<IShaderResourceBinding>& out); // -> Frame/EffectTextures.cpp: a binding of the layer layout, effect image sets included

    // ---- Extended effect parameters: floats kFxFloats .. kFxTotalFloats - 1 of an effect (Frame/EffectTextures.cpp) ----
    // ONE dynamic STRUCTURED buffer of float4 (kMaxFx * kFxExtVec4 elements), seen by the effect HLSL as g_FxPX. A dynamic variable of the layer layout like g_FxTex0..7, bound by BindFxTextures into every binding
    // at once. A draw whose chain has extended parameters (DrawCmd::FxExt) writes them with UploadFxExt right before its CommitShaderResources; every other draw never touches the buffer.
    RefCntAutoPtr<IBuffer> FxExtBuf;
    bool EnsureFxExtBuf();                                                      // -> Frame/EffectTextures.cpp: creates the buffer on first use (false = the device refused)
    void TouchFxExt();                                                          // -> Frame/EffectTextures.cpp: maps it once (nothing written): call at the start of every frame, see there why
    void UploadFxExt(const DrawCmd& d, const int* effectBySlot, int slotCount); // -> Frame/EffectTextures.cpp: effectBySlot[s] = the chain index of the effect the shader reads as slot s
    void UploadTransExt(const TransExtData& ext);                               // -> Frame/EffectTextures.cpp: writes floats 16..127 into slot 0 of g_FxPX

    // ---- Stage 05: depth / matte pictures of a layer's source (Api/Layers.cpp SR_SetLastDrawAux, Frame/EffectTextures.cpp BindAux) ----
    struct AuxExtTex
    {
        uint64_t                Key       = 0;
        uint64_t                Gen       = 0;   // identity of the wrapper (the static result cache)
        uint64_t                LastFrame = 0;
        RefCntAutoPtr<ITexture> Tex;
    };
    std::vector<AuxExtTex> AuxExt;
    std::vector<uint8_t>   AuxBgraScratch;
    // ---- Stage 08: the time window of an effect (Frame/Temporal.cpp, Shaders/LayerShaders.h kPSTimeDecl) ----
    struct TmpArray
    {
        RefCntAutoPtr<ITexture> Tex;                 // a Texture2DArray, one slice per frame of a window
        int                     W = 0, H = 0, N = 0;
        TEXTURE_FORMAT          Fmt = TEX_FORMAT_UNKNOWN;
        uint64_t                LastRun = 0;         // PrepareTemporal run it was last handed out in (an entry used in a run is never given to a second draw)
    };
    std::vector<TmpArray> TmpArrays;
    uint64_t              TmpRun = 0;
    // The persistent ring of the time windows: the clip's source pictures kept as our own GPU copies, by (clip, key), so playing forward decodes ONE new picture a frame instead of the whole window.
    // Touched by the render thread (PrepareTemporal) and by the decode thread (SR_TemporalRingHas): TmpRingMutex.
    struct TmpRingEntry
    {
        int                     Clip = 0;
        int64_t                 Key  = 0;
        RefCntAutoPtr<ITexture> Tex;
        uint32_t                W = 0, H = 0;
        TEXTURE_FORMAT          Fmt     = TEX_FORMAT_UNKNOWN;
        uint64_t                LastRun = 0;
    };
    std::vector<TmpRingEntry> TmpRing;
    std::mutex                TmpRingMutex;
    void PrepareTemporal();                                            // -> Frame/Temporal.cpp: before the passes, copies each temporal layer's pictures into its texture array (sets DrawCmd::TmpArr)
    void BindTemporal(IShaderResourceBinding* srb, ITexture* frames);  // -> Frame/EffectTextures.cpp: g_AuxTime of one binding (null = the placeholder)
    void BindAux(IShaderResourceBinding* srb, ITexture* depth, ITexture* matte); // -> Frame/EffectTextures.cpp: g_AuxDepth / g_AuxMatte of one binding (null = the placeholder)
    void BindDrawAux(IShaderResourceBinding* srb, const DrawCmd& d);              // -> Frame/EffectTextures.cpp: the aux pictures of this draw (no-op for a draw without)
    void ClearDrawAux(IShaderResourceBinding* srb, const DrawCmd& d);             // -> Frame/EffectTextures.cpp: back to the placeholders after the draw (a decoder texture must not stay bound)

    // ---- Stage 07: the backdrop of an effect (Frame/Backdrop.cpp, Shaders/LayerShaders.h kPSBackdropDecl) ----
    struct BackdropRect
    {
        int  X0 = 0, Y0 = 0, X1 = 0, Y1 = 0; // canvas pixels, X1 / Y1 exclusive
        int  W() const { return X1 - X0; }
        int  H() const { return Y1 - Y0; }
        bool Empty() const { return X1 <= X0 || Y1 <= Y0; }
    };
    RefCntAutoPtr<ITexture> BackdropTex;               // the copy of the canvas under the layer (top left = the rectangle), full mip chain, canvas format
    int                     BackdropTexW = 0, BackdropTexH = 0;
    BackdropRect            BackdropCapRect;           // what BackdropTex holds this frame
    size_t                  BackdropGroupFirst = 0, BackdropGroupEnd = 0; // draw indices (first, last + 1) that share the copy; End = 0: no copy taken in this frame yet
    uint64_t                BackdropCopies = 0, BackdropShared = 0, BackdropPixels = 0; // this frame
    void BindBackdrop(IShaderResourceBinding* srb, ITexture* backdrop);   // -> Frame/EffectTextures.cpp: g_AuxBackdrop of one binding (null = the placeholder)
    bool DrawWantsBackdrop(const DrawCmd& d) const;                       // -> Frame/Backdrop.cpp: the chain holds a working effect with `sparky:backdrop`
    float BackdropReachOf(const DrawCmd& d) const;
    bool BackdropRectOf(const DrawCmd& d, const Mat4& viewProj, BackdropRect& out) const;
    bool BackdropGroupable(const DrawCmd& d) const;
    void PlanBackdropGroup(size_t first, const Mat4& viewProj, BackdropRect& unionRect, size_t& lastIndex); // the consecutive layers that share the copy taken for `first`
    bool EnsureBackdropTex(int w, int h);
    bool CaptureBackdrop(const BackdropRect& r);                          // canvas resolved + rectangle copied + mips; leaves the render targets unbound

    std::unordered_map<int, ShaderEffect>     ShaderEffects;     // shader effects of the Effects panel by index (>= 1), see Pipelines/EffectPipeline.cpp
    std::unordered_map<std::string, EffectChain> EffectChains;  // built pipelines by "transition|effect,effect,..."
    std::unordered_map<int, TransitionEffect> TransitionEffects; // shader transitions by effect index (>= 1), see Pipelines/TransitionPipeline.cpp
    Slot                 Bg;    // the black canvas, drawn first (so its bounds show against the grey window)
    // Adjustment layers (see SR_AddAdjustment, Frame/Canvas.cpp EnsureAdjust): a copy of the canvas taken mid frame, which the layer's effect chain reads
    RefCntAutoPtr<ITexture>               AdjSnap;
    RefCntAutoPtr<IShaderResourceBinding> AdjSrb;
    RefCntAutoPtr<IBuffer>                AdjCb;
    int                                   AdjW = 0, AdjH = 0;
    // Isolated 3D objects (see SR_BeginIsolate, Frame/Canvas.cpp EnsureIsolate): the object is drawn into IsoMS (multisampled, only with MSAA) / IsoRT (what the effect chain reads: premultiplied colour,
    // transparent where the object is not), both cleared to transparent for every object. Same size and format as the canvas.
    RefCntAutoPtr<ITexture>               IsoMS;
    RefCntAutoPtr<ITexture>               IsoDS;                       // a copy of the canvas depth buffer an isolated object is drawn against while the depth of field is on, so the canvas depth never holds the object's ORIGINAL silhouette (see EnsureIsoDepth)
    int                                   IsoDsW = 0, IsoDsH = 0, IsoDsSamples = 0;
    RefCntAutoPtr<ITexture>               IsoRT;
    RefCntAutoPtr<IShaderResourceBinding> IsoSrb;
    RefCntAutoPtr<IBuffer>                IsoCb;
    int                                   IsoW = 0, IsoH = 0;
    // Blend modes (see SR_SetLastDrawBlend, Frame/BlendComposite.cpp): the pass that mixes the isolate target (the blended layer alone) with a copy of the canvas
    RefCntAutoPtr<IPipelineState>         BlendPso;
    RefCntAutoPtr<IShaderResourceBinding> BlendSrb;
    RefCntAutoPtr<IBuffer>                BlendCb;
    bool                                  BlendFailed = false;
    // Stage 03 pair transitions (see SR_SetLastDrawPairTransition, Frame/PairComposite.cpp): each clip of a pair is drawn ALONE into its own canvas sized target (PairMS / PairRT, premultiplied, transparent where
    // the clip is not), then one full canvas pass runs the pair shader over both. Same format and sample count as the canvas, so every layer pipeline draws into them unchanged.
    RefCntAutoPtr<ITexture>               PairMS[2];
    RefCntAutoPtr<ITexture>               PairRT[2];
    RefCntAutoPtr<IShaderResourceBinding> PairSrb;
    RefCntAutoPtr<IBuffer>                PairCb;
    int                                   PairW = 0, PairH = 0;
    RefCntAutoPtr<IPipelineState>         PairFallbackPso; // a plain cross dissolve of the two roles: used while a pair shader compiles, and when it failed
    bool                                  PairFallbackTried = false;
    uint64_t                              PairFrameCount = 0; // pair composites this frame
    std::vector<Slot>    Slots;
    std::vector<DrawCmd> Draws;
    int CanvasW = 1920, CanvasH = 1080;

    // ================================================================ BACKEND: D3D11 shared device / D3D12 / Vulkan
#ifdef _WIN32
    RefCntAutoPtr<IRenderDeviceD3D11> Dev11;     // only when attached to a host D3D11 device (SR_CreateShared)
    RefCntAutoPtr<IRenderDeviceD3D12> Dev12;     // only on the process-wide D3D12 device (SR_CreateD3D12Shared)
#endif
    bool                              Shared  = false;
    bool                              D12     = false;
    bool                              Vk      = false;
    uint64_t                          FrameId = 0;

    // ================================================================ CANVAS: the offscreen picture at the project resolution, blit into the window
    // The canvas: layers are drawn into this texture at the project's own resolution, then it is scaled into the window
    RefCntAutoPtr<ITexture>               CanvasRT;
    int                                   RtW = 0, RtH = 0;
    bool                                  CanvasValid = false;   // CanvasRT holds a finished picture (Redraw can just blit it again)
    RefCntAutoPtr<ITexture>               CanvasStaging;         // CPU readable copy of CanvasRT (SR_ReadCanvas): made on first use, again when the canvas size changes
    int                                   StagingW = 0, StagingH = 0;

    // Pipelined 3-slot async readback + GPU BGRA->NV12 (BT.709 TV range) conversion
    static constexpr int                  kReadbackRing = 3;
    struct AsyncReadSlot
    {
        RefCntAutoPtr<ITexture> BgraStaging;
        RefCntAutoPtr<ITexture> YStaging;
        RefCntAutoPtr<ITexture> UvStaging;
        uint64_t                FenceValue = 0;
        int                     W = 0, H = 0, Format = 0; // Format: 0 = BGRA, 1 = NV12
        bool                    InUse = false;
    };
    RefCntAutoPtr<ITexture>               Nv12YRT, Nv12UvRT;
    int                                   Nv12W = 0, Nv12H = 0;
    RefCntAutoPtr<IPipelineState>         Nv12YPso, Nv12UvPso;
    RefCntAutoPtr<IShaderResourceBinding> Nv12YSrb, Nv12UvSrb;
    ITexture*                             Nv12BoundCanvas = nullptr;
    RefCntAutoPtr<IFence>                 ReadbackFence;
    uint64_t                              ReadbackFenceNext = 0;
    AsyncReadSlot                         ReadbackSlots[kReadbackRing];
    int                                   ReadbackCursor = 0;
    void                                  ResetReadback();       // -> Api/ReadbackApi.cpp

    bool                                  CaptureBackBuffer  = false;
    RefCntAutoPtr<ITexture>               BackBufferStaging;
    int                                   BackBufferStagingW = 0, BackBufferStagingH = 0;
    std::vector<uint8_t>                  BackBufferCpu;
    int                                   BackBufferW = 0, BackBufferH = 0;
    RefCntAutoPtr<IPipelineState>         BlitPoint, BlitLinear;
    RefCntAutoPtr<IShaderResourceBinding> BlitPointSrb, BlitLinearSrb;

    // ================================================================ OVERLAY
    // On-screen controls of the viewer (see SR_SetOverlay): drawn in window pixels after the blit
    std::vector<OverlayQuad>              Overlay;
    // The viewer's zoom and pan (SR_SetViewTransform): the letterboxed canvas is scaled about its centre by ViewZoom and moved by (ViewPanX, ViewPanY) window pixels
    float                                 ViewZoom = 1.f, ViewPanX = 0.f, ViewPanY = 0.f;
    RefCntAutoPtr<IPipelineState>         OverlayPso;
    RefCntAutoPtr<IShaderResourceBinding> OverlaySrb;
    RefCntAutoPtr<IBuffer>                OverlayVb;               // every quad of the overlay as 6 vertices, drawn with ONE Draw (no limit on the number of quads)
    Uint32                                OverlayVbCapacity = 0;   // in vertices
    std::vector<ViewVertex>               OverlayVerts;            // scratch, reused every frame
    // Smooth edges: the quads are drawn into a window sized MULTISAMPLED target (same sample count as the canvas), resolved into OverlayRT and put over the window
    // (OverlayCompPso, premultiplied alpha). All of it is optional: when one part cannot be made the overlay is drawn straight into the window (OverlayPso), jagged but there.
    RefCntAutoPtr<IPipelineState>         OverlayMsPso;
    RefCntAutoPtr<IShaderResourceBinding> OverlayMsSrb;
    RefCntAutoPtr<IPipelineState>         OverlayCompPso;
    RefCntAutoPtr<IShaderResourceBinding> OverlayCompSrb;
    RefCntAutoPtr<ITexture>               OverlayMS, OverlayRT;
    int                                   OverlayTexW = 0, OverlayTexH = 0;
    bool                                  OverlayTexFailed = false; // creating the targets failed for this window size: do not try again every frame

    // ================================================================ DEPTH + MSAA
    // Depth + multisampling for the canvas. SampleCount 1 = no MSAA (CanvasMS stays null and the layers are drawn straight into CanvasRT).
    int                                   SampleCount = 1;
    RefCntAutoPtr<ITexture>               CanvasMS;
    RefCntAutoPtr<ITexture>               CanvasDS;

    // ================================================================ 3D SCENE: camera, lights, meshes
    // 3D: camera, lights and the built-in meshes
    float                                 CameraDistance = 0.f;                       // 0 = orthographic, > 0 = perspective camera on +Z at this distance
    // Depth of field of the camera (SR_SetDepthOfField, Frame/DepthOfField.cpp). Perspective camera only. Keeps its values until changed.
    bool                                  DofEnabled       = false;
    float                                 DofFocusDistance = 0.f;                     // distance of the plane that is in focus from the camera, world units
    float                                 DofAmount        = 0.f;                     // 0..100: how blurred what is out of focus gets (100 = a radius of 3 % of the canvas height for the farthest background)
    bool                                  DofDepthFailed   = false;                   // the canvas depth buffer could not be made readable: the effect stays off (EnsureCanvas does not try again until the canvas changes)
    bool DofWanted() const { return DofEnabled && DofAmount > 0.001f && DofFocusDistance > 0.f && CameraDistance > 0.f && !ViewActive; }

    // The Sky clip (SR_SetSky, Frame/SkyWeather.cpp): SkyData is what SceneSky.Pack (C#) wrote, 14 float4 (see Shaders/SkyShaders.h for the slots). Keeps its values until changed.
    bool                                  SkyEnabled = false;
    float                                 SkyData[56] = {};
    // Fog (slot 10.w), rain (slot 11.x) or snow (slot 11.y) to draw over the 3D scene (works in the scene view too)
    bool WeatherWanted() const { return SkyEnabled && (SkyData[43] > 1e-6f || SkyData[44] > 0.002f || SkyData[45] > 0.002f); }
    // The canvas depth buffer must be readable by a shader: the depth of field and the weather read it
    bool DepthReadWanted() const { return DofWanted() || WeatherWanted(); }
    float                                 Ambient[3]     = {0.30f, 0.30f, 0.30f};
    std::vector<SRLight>                  Lights;
    RefCntAutoPtr<IPipelineState>         MeshPso;
    RefCntAutoPtr<IPipelineState>         MeshMaskPso;     // opaque post-prepass variant: DepthWrite = False, Blend = False (shares MeshSrb)
    RefCntAutoPtr<IShaderResourceBinding> MeshSrb;
    RefCntAutoPtr<IBuffer>                MeshCb, LightCb;
    MeshData                              Meshes[2];                                  // SR_MESH_CUBE, SR_MESH_SPHERE
    // Depth pre pass pipelines (RenderCanvas.cpp prepass): the same vertex shader as the colour pipelines (so the depth is bit identical and LESS_EQUAL keeps passing), colour writes
    // masked off, and NO pixel shader for opaque parts. Cut out parts get the tiny alpha test shader (kMeshDepthPS). SPARKYEDIT_RT_DEPTHONLY_PREPASS=0 goes back to the old way
    // (the full ray query shader returning black); the prepass also falls back by itself per part when one of these cannot be made.
    RefCntAutoPtr<IPipelineState>         MeshDepthPso;                               // built-in cube / sphere
    RefCntAutoPtr<IShaderResourceBinding> MeshDepthSrb;
    RefCntAutoPtr<IPipelineState>         ModelDepthPso;                              // opaque model parts: no pixel shader
    RefCntAutoPtr<IPipelineState>         ModelDepthCutoutPso;                        // cut out parts: alpha test only
    bool                                  DepthOnlyPrepass = GetEnvInt("SPARKYEDIT_RT_DEPTHONLY_PREPASS", 1) != 0;
    // Cheaper depth only vertex path (needs DepthOnlyPrepass): the pre pass pipelines use their own vertex shaders that only compute the clip position (no normal, no world position,
    // no varyings) and opaque parts read a position only vertex buffer (MeshData::PosVB, 12 bytes per vertex instead of 32). The clip position is computed with `precise` maths in both
    // this and the colour vertex shader so the depth stays bit identical. SPARKYEDIT_RT_DEPTHVS=0 goes back to the colour vertex shader in the pre pass.
    bool                                  DepthVs             = GetEnvInt("SPARKYEDIT_RT_DEPTHVS", 1) != 0;
    bool                                  MeshDepthPosStream  = false; // MeshDepthPso reads MeshData::PosVB (set by CreateMeshPipeline)
    bool                                  ModelDepthPosStream = false; // ModelDepthPso (opaque parts) reads MeshData::PosVB (set by CreateModelPipeline)
    bool                                  MeshReady = false;

    // ================================================================ IMPORTED MODELS
    // Imported glTF models: same shaders as the meshes (MODEL variant, base colour texture), parts uploaded by SR_ModelPartCreate
    RefCntAutoPtr<IPipelineState>         ModelPso;
    RefCntAutoPtr<IPipelineState>         ModelMaskPso;    // opaque post-prepass variant: DepthWrite = False, Blend = False (shares m.Srb)
    RefCntAutoPtr<IPipelineState>         ModelBlendPso;   // the same pipeline, depth tested but NOT written: see-through surfaces do not hide each other
    RefCntAutoPtr<ITexture>               WhiteTex;
    RefCntAutoPtr<ITexture>               FlatNormalTex;
    std::vector<RefCntAutoPtr<ITexture>>  PbrTextures; // 1-based handles: handle - 1
    std::vector<MeshData>                 ModelParts;
    bool                                  ModelReady = false;
    std::string                           MeshError;

    // ================================================================ RAY TRACED SHADOWS
    // Shadows (SR_SetShadows): the host's settings. Shadows are ray traced ONLY, there is no shadow map and no fallback to one.
    RtSettings                            RtSet;
    // tan of the sun's half angle: Softness 0..1 -> 0..0.06. With contact hardening on the sun is 2x larger: the soft edge then grows visibly with the gap between caster and
    // receiver (a real sun, tan 0.005, gives a penumbra of a pixel or two in a scene this size, so the effect would never show).
    // size of a bulb's glowing ball as a fraction of its Range: Softness 0..1 -> 0..0.03, 2x larger with contact hardening on (see above)
    float BulbBallFraction() const { return std::clamp(RtSet.Softness, 0.f, 1.f) * 0.03f * (g_contactHardening.load() != 0 ? 2.f : 1.f); }
    float SunTanHalfAngle() const { return std::clamp(RtSet.Softness, 0.f, 1.f) * 0.06f * (g_contactHardening.load() != 0 ? 2.f : 1.f); }

    // Ray traced shadows (RtShadows.h): BLAS per mesh + a TLAS of the casters, the receivers trace rays with RayQuery. Needs D3D12 + DXR 1.1; without it nothing casts a shadow.
    SparkyRt::RayTracedShadows            Rt;
    bool                                  RtWanted    = GetEnvInt("SPARKYEDIT_RT_SHADOWS", 1) != 0;   // the host's switch (SR_SetRayTracedShadows); 0 in the environment = never
    bool                                  RtShadersOk = false;     // the receiver shaders were built with the ray query path
    std::string                           RtStatus    = "not probed"; // why the ray traced sun shadow is on / off (SR_RayTracedShadowsStatus)
    RefCntAutoPtr<IShader>                RtMeshPs, RtModelPs;      // the compiled RT variants (made by ProbeRtShaders, taken by the pipelines)
    std::string                           RtDiag;                  // one line: what the ray traced sun shadow decided this frame and why (SR_RayTracedShadowsFrameInfo)
    int                                   RtLight     = -1;        // light index the ray traced shadow serves this frame (-1 none)
    bool                                  RtActiveFrame = false;   // this frame's sun is a ray traced one (its cut out casters are in the TLAS too, alpha tested by the ray query)
    unsigned                              RtBulbBits  = 0;         // bit k: light k is a point light (a bulb) traced with rays this frame; 0 = none (no ray tracing, or no bulb may cast)
    uint32_t                              RtBoundEpoch = 0;
    int                                   RtCasterCount = 0;       // opaque casters handed to the ray traced shadows this frame (SRFrameStats.ShadowCasters)
    // Measuring variants of the ray traced sun (SR_SetRayTracedShadowsMode / SPARKYEDIT_RT_MODE), so the cost of each part can be told apart with the GPU timing log:
    //   0 as shipped (12 rays in a penumbra, bilinear alpha)   1 adaptive rays   2 adaptive + one texel alpha   3 one ray (hard shadow)   4 cut out candidates all rejected
    //   (traversal cost without alpha reads)   5 cut outs left out of the TLAS   6 the sun is not traced at all (everything else as is)
    //   7 adaptive rays + a depth pre pass   8 depth pre pass only (12 rays)   9 one ray + depth pre pass.   Variants 7..9 draw the scene's depth first (alpha test only), so the
    //   ray query shader runs once per pixel instead of once per overlapping fragment (dense foliage overlaps a lot).
    //   10..16 = the SHADOW MASK PASS: after the depth pre pass a compute shader traces the sun's rays from the depth buffer (one thread per pixel of a reduced resolution grid),
    //   a second one filters that up to the canvas size, and the receivers read one texel. 10 = 1/2 resolution, up to 8 rays (High)   11 = 1/3 resolution, up to 4 rays (Medium,
    //   the default)   12 = 1/4 resolution, one ray (Low)   13 full resolution, one ray   14 half resolution, no rays at all (what the pass costs without them)   15 full resolution,
    //   up to 12 rays (Ultra)   16 = True RT (full resolution, 16 rays from scratch every frame, full bilinear cutout alpha, no temporal or tile-skip shortcuts).
    int                                   RtMode      = (int)GetEnvInt("SPARKYEDIT_RT_MODE", 11);
    std::string                           RtBench;                 // one line for the perf log: variant, TLAS content, canvas, MSAA (SR_RayTracedShadowsBench)
    void ProbeRtShaders(); // -> Shadows/RtBinding.cpp
    bool BindTlas(IShaderResourceBinding* srb, SHADER_TYPE stage = SHADER_TYPE_PIXEL); // false when the shader has no g_SunTLAS variable or there is no TLAS to bind [-> Shadows/RtBinding.cpp]

    // ================================================================ SHADOW MASK PASS
    // The shadow mask pass (RtMode 10..15, see above). The pipelines exist when the ray query shaders do; the textures follow the canvas size.
    RefCntAutoPtr<IPipelineState>         MaskDepthPso, MaskTracePso, MaskTraceStillPso, MaskUpPso, MaskBlurHPso, MaskBlurVPso; // the denoiser: along x, along y
    // The trace pass writes into one half of a PING PONG pair (visibility / depth / ray count) and reads the other half, last frame's result, as its history. The bindings that touch the pair
    // exist once per half: index = the half that was WRITTEN by the pass (trace: written, history = the other).
    RefCntAutoPtr<IShaderResourceBinding> MaskDepthSrb;
    RefCntAutoPtr<IShaderResourceBinding> MaskTraceSrb[2], MaskUpSrb[2], MaskBlurHSrb[2], MaskBlurVSrb[2];
    // The IN PLACE trace (a still camera): its history is the half it writes, so a skipped tile costs nothing. Index = that half (= MaskPing). Optional: absent when it did not build (or SPARKYEDIT_RT_INPLACE=0).
    RefCntAutoPtr<IShaderResourceBinding> MaskTraceStillSrb[2];
    RefCntAutoPtr<ITexture>               MaskTileSettle;             // R32_UINT, one texel per 8x8 grid tile: bit 0 = converged, bit 1 = holds a penumbra (see kMaskTraceMainCS)
    RefCntAutoPtr<ITexture>               MaskNearest;                // canvas sized, single sample: the nearest depth of every pixel (resolved from the multisampled depth buffer once per frame)
    RefCntAutoPtr<IBuffer>                MaskCb;
    RefCntAutoPtr<ITexture>               MaskTileFlag;               // R32_UINT, one texel per 8x8 grid tile: the stamp of the last mask pass whose trace left a partly shadowed texel in the tile (the denoiser skips tiles without one)
    bool                                  MaskBlurV2      = false;    // the denoiser pipelines are the tile flag aware ones (32x8 / 8x32 thread groups)
    uint32_t                              MaskStamp       = 0;        // counts mask passes (the stamp written into MaskTileFlag)
    int                                   MaskStillRun    = 0;        // consecutive still frames (first mask pass of a frame): the denoiser goes from half to quarter rate once the history is converged
    bool                                  MaskDenForeign  = true;     // MaskDen holds the result of a later pass of a frame (another depth buffer): no half rate update until a full one
    RefCntAutoPtr<ITexture>               MaskBlurTmp, MaskDen;       // the denoiser's intermediate (after the pass along x) and result (after the pass along y), 2 slices each
    RefCntAutoPtr<ITexture>               MaskHalfVis[2], MaskHalfDepth[2], MaskHalfAge[2]; // the reduced resolution grid (ping pong): visibility + penumbra, the depth it was traced for, the rays accumulated
    RefCntAutoPtr<ITexture>               MaskTex;                    // canvas sized mask the receivers read (the same object as MaskHalfVis when the reduction is 1)
    RefCntAutoPtr<ITexture>               MaskDummy;                  // 1x1: bound to g_RtMask where the mask is not used (a dynamic variable must always hold something)
    bool                                  MaskPsoOk       = false;    // both compute pipelines were created
    bool                                  CanvasDsReadable = false;   // the canvas depth buffer can be read by a shader
    // Shadow trace governor (RunMaskPass): the trace is cut into bands that are timed, so a heavy view (the whole forest in one picture) costs frame rate, never a GPU timeout.
    int                                   RtGovLevel = 0;     // 0 = as asked, 1..3 = fewer rays per pixel (4 / 2 / 1), 4 = one ray and at most every 2nd pixel
    int                                   RtGovCalm  = 0;     // frames in a row that were cheap enough to try a better level
    bool                                  RtGovArmed = true;  // true: the next trace is timed band by band (first frame, after a level change)
    bool                                  MaskLive        = false;    // the mask of the CURRENT depth buffer is valid (set by RunMaskPass, cleared when the depth is thrown away)
    int                                   MaskScale = 0, MaskW = 0, MaskH = 0;
    // Temporal accumulation of the shadow mask (see kMaskTraceMainCS). SPARKYEDIT_RT_TEMPORAL=0 switches it off (every frame traced from scratch, as before).
    int                                   MaskPing = 0;               // the half of the ping pong pair that holds the latest accumulated frame
    bool                                  MaskHistValid = false;      // that half is a usable history (cleared by ReleaseMask, a cut short trace, a frame that did not run the mask pass)
    uint64_t                              MaskFrameSerial = 0, MaskHistSerial = 0; // canvas frames counted / the frame the history was made in
    int                                   MaskRunsThisFrame = 0;      // mask passes run so far in this canvas frame (only the first one accumulates: later ones have another depth buffer)
    uint32_t                              MaskSampleCounter = 0;      // frame counter of the per frame ray pattern
    Mat4                                  MaskPrevCam{};              // the camera matrix of the history
    uint64_t                              MaskPrevKey = 0;            // hash of the lights / settings of the history
    bool                                  MaskPrevCamValid = false;
    static bool MaskParams(int mode, int& rays, bool& adaptive, int& scale); // false when `mode` is not a shadow mask variant [-> Shadows/MaskPipelines.cpp]
    bool CreateMaskPipelines(); // -> Shadows/MaskPipelines.cpp
    void ReleaseMask(); // -> Shadows/MaskPipelines.cpp
    bool EnsureMask(int scale); // -> Shadows/MaskPipelines.cpp
    bool MaskModeOn() const; // -> Shadows/MaskPipelines.cpp
    bool RunMaskPass(const Mat4& camera, ITextureView* rtv, ITextureView* dsv); // -> Shadows/MaskPass.cpp
    // ---- shadow cost accounting (the host's A/B mode, see ShadowPerf.h CostStateId and SR_SetShadowCostForce) ----
    // CostForce: -1 = follow the settings (shadows as the user has them), 0 = Off, 1 = pre pass only, 2 = Full (the settings, labelled). Off / pre pass only skip EVERYTHING shadow related
    // (no caster gather, TLAS, light select, diagnostics strings, mask pass; the colour shaders do not trace), so the difference to Full is the true cost of shadows.
    int  CostForce       = -1;
    bool CostPrepassOnly = false;               // this frame: only the depth pre pass runs (RtMode >= 7 and the host has shadows on)
    int  CostState       = 0;                   // the state of the frame being recorded (CostStateId), updated by RenderRtShadows
    int  CostStateAge    = 0;                   // frames in a row in CostState (GPU samples of the first kCostSettleFrames are not counted: temporal history / TLAS binding settle)
    static constexpr int kCostSettleFrames = 4;
    void CostStateUpdate(); // -> Shadows/RtFrame.cpp
    // The diagnostics strings (RtDiag / RtBench / g_ctxBuf) cost CPU every frame, so they are rebuilt once per ~30 frames (and when tracing starts / stops). SPARKYEDIT_SHADOW_DIAG=1: every frame.
    bool RtDiagNow       = true;                // this frame builds the strings
    int  RtDiagCountdown = 0;
    bool RtDiagForce     = true;                // rebuild next frame (the tracing state changed)
    bool RtWasTracing = false;                  // the previous frame traced the sun (the TLAS is bound again when tracing resumes)
    std::string RtBindInfo;                     // what the last BindTlasEverywhere did (goes into the log line)
    void BindTlasEverywhere(); // -> Shadows/RtBinding.cpp

    // ---- NORMAL SHADOWS (SUN CASCADED SHADOW MAP) ----
    RefCntAutoPtr<ITexture>               SunSmTex;
    RefCntAutoPtr<ITextureView>           SunSmDsv[kSunCascadeCount];
    RefCntAutoPtr<ITextureView>           SunSmSrv;
    RefCntAutoPtr<ITexture>               SunSmDummy;
    RefCntAutoPtr<ITextureView>           SunSmDummySrv;
    int                                   SunSmSize = 0;
    RefCntAutoPtr<IPipelineState>         SmMeshPso;
    RefCntAutoPtr<IPipelineState>         SmModelCutoutPso;
    RefCntAutoPtr<IShaderResourceBinding> SmMeshSrb;
    RefCntAutoPtr<IShaderResourceBinding> SmModelCutoutSrb;
    IShaderResourceVariable*              SmCutoutBaseTexVar = nullptr;
    bool                                  SmMeshPosStream    = false;
    bool                                  SmPipelinesTried   = false;
    bool                                  SmPipelinesOk      = false;
    int                                   SmSunLight         = -1;
    Mat4                                  SmLightVP[kSunCascadeCount] = {};
    float                                 SmSplits[3]        = {12.f, 48.f, 220.f};
    float                                 SmTexelWorld[3]    = {0.01f, 0.04f, 0.2f};
    bool EnsureSunShadowMap(int size);       // -> Shadows/ShadowMap.cpp
    bool CreateShadowMapPipelines();         // -> Shadows/ShadowMap.cpp
    void RenderSunShadowMap(const Mat4& camera); // -> Shadows/ShadowMap.cpp
    // ================================================================ SCENE SETTINGS from the host
    float                                 SpecularScale  = 1.f;              // multiplies every specular highlight
    // ---- Scene Viewer: Present on its own thread (Frame/Present.cpp). IDXGISwapChain::Present can wait for the display / the compositor for a whole refresh; done inside the
    // shared render lock that stalled the camera viewer. The draw records + flushes under the lock, a presenter thread calls DXGI Present without any lock.
    struct AsyncPresentState
    {
        std::mutex              Mtx;
        std::condition_variable Cv;
        std::thread             Thread;
#ifdef _WIN32
        IDXGISwapChain*         Dxgi     = nullptr; // kept alive by Swap
        UINT                    Interval = 0;
#else
        unsigned int            Interval = 0;
#endif
        bool                    Pending  = false;
        bool                    Stop     = false;
        double                  SumMs = 0, MaxMs = 0; // how long IDXGISwapChain::Present took on the presenter thread (SR_AsyncPresentStats reads and resets)
        int                     Count = 0;
        // Diagnostics (SR_AsyncPresentDiag reads and resets): why does a Present take long? WakeMs = queued -> the presenter thread started it; Overlap = Presents that began while
        // the OTHER renderer's presenter thread was inside its own Present (and their total time); Bucket = Presents shorter than 1 / 4 / 8 ms / longer.
        std::chrono::steady_clock::time_point QueuedAt{};
        double                  WakeSumMs = 0, WakeMaxMs = 0, OverlapMs = 0;
        int                     OverlapCount = 0, Bucket[4] = {0, 0, 0, 0};
        // Frames already queued for the display (GetLastPresentCount - GetFrameStatistics.PresentCount) when this Present was called: [0] = not available, [1..4] = 0, 1, 2, 3 or more.
        // LongByDepth = of those, the Presents that took 4 ms or more. DescBuffers / DescEffect / DescFlags: the swap chain's own settings.
        int                     Depth[5] = {0, 0, 0, 0, 0}, LongByDepth[5] = {0, 0, 0, 0, 0};
#ifdef _WIN32
        UINT                    DescBuffers = 0, DescEffect = 0, DescFlags = 0, MaxLatency = 0;
#else
        unsigned int            DescBuffers = 0, DescEffect = 0, DescFlags = 0, MaxLatency = 0;
#endif
        bool                    LatencyApplied = false; // SPARKYEDIT_CAM_MAX_LATENCY was set on this swap chain
    } AP;
    std::atomic<bool> PresentInFlight{false}; // a Present of this swap chain is queued / running: the back buffer must not be drawn into
    bool PresentAsync(Uint32 interval);       // -> Frame/Present.cpp: false = not possible, present synchronously
    void AsyncPresentLoop();                  // -> Frame/Present.cpp
    void WaitPresentIdle();                   // -> Frame/Present.cpp: before a resize / destroy
    bool WaitPresentIdleFor(int ms);          // -> Frame/Present.cpp: false = the Present was still running after ms
    // Camera viewer: SR_SetAsyncPresent(1) makes the frames drawn from now on present on the presenter thread too (the host sets it only around the preview worker's own
    // frames, under its render lock), so IDXGISwapChain::Present never runs inside the shared lock. 0 = synchronous (playback pacing, export, redraws).
    bool                                  AsyncPresentWanted = false;
    // SR_SetOffscreen: 0 = normal, 1 = offscreen + WaitForIdle (Track, nested), 2 = offscreen pipelined without WaitForIdle (async export bounded by ReadbackFence).
    int                                   OffscreenOnly = 0;
    ~SRRenderer();                            // -> Frame/Present.cpp: stops the presenter thread first
    bool                                  ViewDrawWhilePresenting = false;   // SR_SetViewDrawWhilePresenting: Scene Viewer only. true = while the last Present is still running, a draw renders the scene but skips the blit + Present (uncapped viewer)
    int                                   ViewPresentInterval = -1;          // SR_SetViewPresentInterval: Scene Viewer only. -1 = the default (vsync, or SPARKYEDIT_VIEW_PRESENT_INTERVAL), 0 = no vsync (uncapped), n = Present(n)
    float                                 CullDistance   = 0.f;              // SR_SetCullDistance: Scene Viewer only. Meshes / models entirely farther than this from the eye are skipped; 0 = off

    // ================================================================ SCENE VIEW (free camera), frame statistics
    // Scene view (free camera, see SR_SetViewCamera): the world is drawn straight into a window-sized canvas with this camera
    bool                                  ViewActive = false;
    SRFrameStats                          LastStats{};           // timings of the last frame (SR_GetFrameStats)
    SparkyPerf::Accum                     PerfAcc;               // nanoseconds per shadow phase, summed since the start (SR_ShadowPerfRead, see ShadowPerf.h)

    // ================================================================ GPU TIMING
    // GPU timing: timestamp queries (4 fixed per frame: start, after the ray tracing setup (TLAS update), after the scene pass, before Present, plus up to kGpuMaxMarks - 4
    // "sub" timestamps inside the scene pass, see GpuSub) in a ring, read back a few frames late without ever blocking.
    // D3D11 in Diligent only resolves timestamps when FinishFrame() is called once per frame (see Draw).
    static constexpr int kGpuRing     = 6;
    static constexpr int kGpuMaxMarks = 96;  // unchanged (6 slots x 96 = 576 queries, known to work); the per draw samples are capped to fit (see RenderCanvas)
    struct GpuSlot
    {
        RefCntAutoPtr<IQuery> Q[kGpuMaxMarks];
        bool                  Pending = false;   // the timestamps were written and not read yet
        Uint32                Marked  = 0;       // bit i: fixed timestamp i was written this frame
        int                   N       = 0;       // timestamps written this frame, in order (fixed and sub)
        int                   Fixed[4] = {-1, -1, -1, -1}; // position in the sequence of fixed timestamp i
        int                   Tag[kGpuMaxMarks];  // SparkyPerf phase the GPU time between timestamp k-1 and k belongs to (-1: none)
        uint64_t              Aux[kGpuMaxMarks];  // 0, or a SparkyPerf::DrawAux word: the segment is one profiled draw (SPARKYEDIT_SHADOW_PERF_DRAWS=1)
        Uint64                Seq     = 0;
        int                   CostState   = -1;     // CostStateId of the frame (-1: unknown)
        bool                  CostSettled = false;  // the frame was recorded kCostSettleFrames or more frames after the last state change
        bool                  FinalQ      = false;  // Stage 9: the frame was an export frame (the governor ignores its timing)
    };
    GpuSlot  GpuRing[kGpuRing];
    int      GpuCur       = 0;                   // slot of the frame being recorded
    Uint64   GpuSeq       = 0;
    bool     GpuTiming    = false;               // queries exist and the device supports them
    bool     GpuFrameOpen = false;
    bool     GpuDrawProfile = false;             // SPARKYEDIT_SHADOW_PERF_DRAWS=1: a rotating sample of the frame's draws gets timestamps of its own (see GpuSubDraw)
    Uint32   LastDrawTris = 0;                   // triangles of the last mesh DrawMesh drew (for the per frame counters)
    bool     LastDrawPosStream = false;          // the last DrawMesh used the position only depth vertex stream
    void GpuInit(); // -> Diagnostics/GpuTiming.cpp
    void GpuBegin(); // -> Diagnostics/GpuTiming.cpp
    void GpuMark(int i); // -> Diagnostics/GpuTiming.cpp
    void GpuSub(int phase, int phaseIfFirst = -2); // -> Diagnostics/GpuTiming.cpp
    void GpuSubDraw(int phase, uint64_t aux); // like GpuSub, and the segment is also filed under one draw (aux = SparkyPerf::DrawAux) [-> Diagnostics/GpuTiming.cpp]
    bool DeviceLost = false;
    bool CheckDeviceLost(const char* where); // true when the GPU device was removed (hang / timeout / fault): nothing is drawn any more [-> Frame/Present.cpp]
    void GpuEnd(); // -> Diagnostics/GpuTiming.cpp
    void GpuPoll(); // -> Diagnostics/GpuTiming.cpp

    // ================================================================ SCENE VIEW geometry and HUD
    Mat4                                  ViewProj{};
    float                                 ViewEye[3]   = {0.f, 0.f, 5.f};
    float                                 ViewClear[3] = {0.07f, 0.07f, 0.075f};
    float                                 SurroundColor[3] = {0.22f, 0.22f, 0.24f};
    std::vector<ViewVertex>               ViewGeo[2];            // 0: depth tested, 1: on top of everything
    RefCntAutoPtr<IPipelineState>         GeoPso[2];
    RefCntAutoPtr<IShaderResourceBinding> GeoSrb[2];
    RefCntAutoPtr<IBuffer>                GeoVb;
    Uint32                                GeoVbCapacity = 0;      // in vertices
    RefCntAutoPtr<IPipelineState>         HudPso;
    RefCntAutoPtr<IBuffer>                HudCb;
    HudImage                              Hud[8];

    // ================================================================ GPU TEXT (glyph atlas + batched quads)
    static constexpr int                  kTextAtlasSize = 4096;
    RefCntAutoPtr<ITexture>               TextAtlasTex;
    RefCntAutoPtr<IPipelineState>         TextPso;
    RefCntAutoPtr<IPipelineState>         TextPsoDepth;
    RefCntAutoPtr<IPipelineState>         TextRtPso;
    RefCntAutoPtr<IShaderResourceBinding> TextSrb;
    RefCntAutoPtr<IShaderResourceBinding> TextRtSrb;
    RefCntAutoPtr<IBuffer>                TextCb;
    RefCntAutoPtr<IBuffer>                TextVb;
    Uint32                                TextVbCapacity = 0;
    std::vector<TextVertex>               FrameTextVertices;
    bool                                  TextVbDirty    = false;

    // ================================================================ GPU PARTICLES (instanced camera facing billboards, procedural puff: Shaders/ParticleShaders.h)
    // The host queues the particles of a cloud in WORLD space (SR_AddParticles); every frame the pass sorts them far to near for the camera it is drawn with, uploads them to one dynamic
    // instance buffer and draws each cloud with one instanced call. Depth tested against the scene, never writes depth.
    RefCntAutoPtr<IPipelineState>         ParticlePso[2];            // 0: alpha blended (over), 1: additive
    RefCntAutoPtr<IShaderResourceBinding> ParticleSrb[2];
    RefCntAutoPtr<IBuffer>                ParticleCb;
    RefCntAutoPtr<IBuffer>                ParticleVb;
    Uint32                                ParticleVbCapacity = 0;    // in instances
    std::vector<ParticleInstance>         FrameParticles;            // what the host queued this frame (SR_AddParticles), in queue order
    std::vector<ParticleInstance>         SortedParticles;           // scratch: FrameParticles with every cloud sorted for the camera of this draw (same ranges)
    bool                                  ParticlesReady = false;    // pipelines built: SR_ParticlesSupported
    // GPU driven emitters (SR_AddEmitter): no instance data at all, the vertex shader makes every particle from the emitter's numbers (EmitterConstants)
    RefCntAutoPtr<IPipelineState>         EmitterPso[2];             // 0: alpha blended (over), 1: additive
    RefCntAutoPtr<IShaderResourceBinding> EmitterSrb[2];
    RefCntAutoPtr<IBuffer>                EmitterCb;
    std::vector<SREmitter>                FrameEmitters;             // what the host queued this frame (SR_AddEmitter), in queue order
    // Stage 09: picture emitters (shape 8). One pipeline pair like the classic emitter (alpha / additive); EmitterPicReady = SR_EmitterPicturesSupported.
    RefCntAutoPtr<IPipelineState>         EmitterPicPso[2];
    RefCntAutoPtr<IShaderResourceBinding> EmitterPicSrb[2];
    RefCntAutoPtr<IBuffer>                EmitterPicCb;              // PictureConstants (one SREmitterPicture)
    std::vector<SREmitterPicture>         FramePictures;             // the numbers of the picture emitters queued this frame (DrawCmd::PicIndex)
    bool                                  EmitterPicReady = false;
    bool CreateEmitterPicturePipelines();                            // -> Pipelines/ParticlePipeline.cpp (optional: failing leaves the classic emitters alone)
    bool                                  EmittersReady = false;     // SR_EmittersSupported
    bool CreateEmitterPipelines();                                   // -> Pipelines/ParticlePipeline.cpp
    void DrawEmitter(const DrawCmd& d, const Mat4& camera);          // -> Pipelines/ParticlePipeline.cpp: one GPU driven emitter (called by DrawParticleCloud)
    bool CreateParticlePipelines();                                  // -> Pipelines/ParticlePipeline.cpp
    void PrepareParticles(const Mat4& camera);                       // -> Pipelines/ParticlePipeline.cpp: sorts + uploads FrameParticles for this draw
    void DrawParticleCloud(const DrawCmd& d, const Mat4& camera);    // -> Pipelines/ParticlePipeline.cpp: one cloud, call after PrepareParticles

    // ---- GPU Gaussian blur (Frame/GaussianBlur.cpp, shaders in Shaders/BlurShaders.h): the "Gaussian Blur" effect is a NODE of the pass chain (RunHostBlurPass below): the picture in front of it is reduced (when the
    // sigma is wide) and blurred in two separable passes on the GPU into RGBA16F textures, which the next pass reads.
    RefCntAutoPtr<IShader>                BlurVs;
    RefCntAutoPtr<IPipelineState>         BlurConvertPso, BlurReduceFirstPso, BlurReducePso, BlurPso, BlurMaskCompositePso;
    bool                                  BlurPipelinesTried = false, BlurPipelinesOk = false;
    bool EnsureBlurPipelines();                          // -> Pipelines/BlurPipeline.cpp (built on first use, never at startup)
    bool EnsureBlurWork(BlurWork& w, int srcW, int srcH, int levels);  // -> Frame/GaussianBlur.cpp
    IShaderResourceBinding* BlurResultSrbFor(BlurWork& w, ITexture* tex, IBuffer* cb);  // g_TexA = the result texture, Constants = cb
    void BlurRun(IPipelineState* pso, IShaderResourceBinding* srb, IBuffer* cb, ITexture* dst, int ow, int oh, float mode0, float mode1, float mode3, const float p0[4], const float p1[4]);
    bool BlurPicture(BlurWork& w, IShaderResourceBinding* srcSrb, IBuffer* srcCb, int w0, int h0, float layout, float hd, float alpha, float radiusPct, bool repeat, float refW = 0.f); // refW: the width the radius (%) is of; 0 = w0
    // A Gaussian Blur as a NODE of the pass chain, at its real position. Own pool (HostBlurWorks), indexed by the order of the nodes in a frame. The node reads the picture before it and writes a reduced
    // RGBA16F texture that covers the same extent.
    std::vector<BlurWork>                 HostBlurWorks;
    int                                   HostBlurUsed = 0;
    bool     RunHostBlurPass(const DrawCmd& d, int fx, IShaderResourceBinding* inSrb, ITexture* inTex, IBuffer* cb, float inLayout, float inHd, float alpha, int curW, int curH, float inRoomX, float inRoomY, HostBlurResult& out);
    void     TrimHostBlurs();                                                              // textures of nodes that are gone for a few seconds are given back
    uint64_t HostBlurBytes() const;

    // ---- Stage 06: multi pass effects (Frame/MultiPass.cpp, shaders Shaders/MultiPassShaders.h, pipelines Pipelines/EffectPipeline.cpp GetSubPassPso). An effect with a pass table (SR_RegisterEffectPasses) is a NODE of
    // the chain like the Gaussian Blur: it reads the picture before it and runs its sub-passes into textures of its own (MultiWorks, indexed by the order of the nodes in a frame); the next pass reads the last one.
    // Kill switch SPARKYEDIT_FX_MULTIPASS_EFFECTS=off: only the final pass runs, every extra bound to the node's own input (a degraded but safe look).
    std::vector<MultiWork>                MultiWorks;
    int                                   MultiUsed = 0;
    static bool MultiPassEffectsEnabled();                                                  // SPARKYEDIT_FX_MULTIPASS_EFFECTS (read once)
    IPipelineState* GetSubPassPso(int effect, int pass, bool* building);                    // -> Pipelines/EffectPipeline.cpp: null = compiling (*building = true) or failed (the effect is marked failed)
    // inSrb / inTex / inLayout / inHd / alpha / cb: the picture the node reads, as for RunHostBlurPass (inTex = its ITexture when it is a premultiplied pass texture, else null); outW x outH = output size (padded when outRoomX/Y > 0), inRoomX / Y = input room, outRoomX / Y = output room.
    // false = could not run (out.Why); true with out.Skipped = nothing drawn, the input goes on unchanged.
    bool     RunMultiPassNode(const DrawCmd& d, int fx, IShaderResourceBinding* inSrb, ITexture* inTex, IBuffer* cb, float inLayout, float inHd, float alpha, int outW, int outH, float inRoomX, float inRoomY, float outRoomX, float outRoomY, MultiPassResult& out);
    void     TrimMultiWorks();                                                              // textures of nodes that are gone for a few seconds are given back
    uint64_t MultiWorkBytes() const;                                                        // memory of every multi pass work
    uint64_t MultiNodeEstimate(int effectId, int w, int h) const;                           // estimate of one node's textures at an input size (the pool budget)
    std::string FormatPlanNamed(const PassPlan& plan, const int* fxIds) const;              // FormatPlan with multi pass nodes spelled out: <id>#<pass>|<id>#<pass>...                                                        // memory of every host blur work

    // Effect chain report for the host log (group EffectPerformance): one line per effect layer, rebuilt about every 30 frames (every frame with SPARKYEDIT_SHADOW_DIAG=1). Read with SR_GetEffectChainDiag.
    //   line = "L <ordinal> draw=<i> slot=<s> src=<w>x<h> cover=<pixels> mode=<PLAIN|MULTI> why=<text> fx=<id>:<f0,...,f15>;<id>:..."
    //   (ids are the host's ShaderIndex, '!' after the id = did not compile)
    std::string                           FxDiag, FxDiagBuild;
    bool                                  FxDiagNow       = true;
    int                                   FxDiagCountdown = 0;
    uint64_t                              FxLayerCount = 0, FxCoverPixels = 0; // this frame (perf report)

    // ---- The effect passes (Frame/PassExecutor.cpp). A layer's chain is split into passes (Frame/ChainPlanner.h): every pass but the last is drawn into an RGBA16F texture of the pool (before the canvas pass),
    // the last pass is drawn onto the canvas, reading the texture before it. A layer whose effects cannot run this frame is drawn without them and the reason is logged (line "M ... why=..." of the effect report).
    std::vector<PoolTex>                  TexPool;                // the pass textures
    std::vector<MpDraw>                   MpOfDraw;               // per draw, rebuilt every frame by PrepareChainPasses
    uint64_t                              MpLayerCount = 0, MpTexPasses = 0, MpPixels = 0, MpPoolKB = 0; // this frame (perf report)
    // Stage 3: pass size policy + pool budget (Frame/PassExecutor.cpp).
    //   SPARKYEDIT_FX_QUALITY  (default 1.0, 0.25 .. 1.0): preview only, scales the pass size (the governor of Stage 9 will drive it).
    //   SPARKYEDIT_FX_POOL_MB  (default 1536): budget of the pass pool. Preview: the biggest layers get smaller passes until it fits (logged). Export: nothing is reduced (only logged).
    //   SR_SetFinalQuality(1) (the export, Features/Windows/ExportWindow) = pass size is the source's own size, quality 1.
    bool                                  FinalQuality = false;
    float                                 FxQuality = -1.f;       // -1 = not read yet
    int                                   FxPoolMB  = -1;         // -1 = not read yet
    std::vector<MpSizeMemory>             MpSizeMem;              // per slot
    uint64_t                              MpScaled = 0, MpDegradedCount = 0, MpOverBudget = 0, MpBudgetKB = 0, MpPadded = 0; // this frame (perf report)
    float FxQualityNow();                                                          // SPARKYEDIT_FX_QUALITY, read once
    uint64_t FxPoolBudgetBytes();                                                  // SPARKYEDIT_FX_POOL_MB, read once
    uint64_t PoolBytes() const;                                                    // memory of every pool texture (busy or free)
    void     TrimPool(uint64_t wantBytes, int keepW, int keepH);                   // frees the oldest FREE textures until the pool + wantBytes fits the budget
    // ---- Stage 8: asynchronous pipelines + warm up (Pipelines/EffectPipeline.cpp). A pipeline for a new effect combination compiles on Diligent's worker threads; until it is READY the layer is drawn without those
    // effects (their pass is skipped), never with a slower shader and never by blocking the frame. Export (FinalQuality) compiles synchronously and waits for anything pending.
    //   SPARKYEDIT_FX_ASYNC  (default on; 0 turns it off): needs the host's opt-in (SR_SetAsyncPipelines, the viewer's renderer) and a device that reports AsyncShaderCompilation.
    //   SPARKYEDIT_FX_WARMUP (default on; 0 turns it off): the pipelines of every registered effect alone are built in the background, a few at a time.
    bool                       AsyncPipelinesWanted = false;
    int                        AsyncFxEnv   = -1;             // -1 = not read yet
    int                        WarmupEnv    = -1;
    int                        AsyncCaps    = -1;             // -1 = not asked yet, 0 = the device cannot compile asynchronously, 1 = it can
    uint64_t                   PsoWaitCount = 0;              // counts every answer "null, still compiling" of GetFusedPso (callers compare it before and after their requests)
    uint64_t                   PsoHeldLayers = 0;             // layer draws held back since the last report
    uint64_t                   PsoReadyEvents = 0;            // pipelines that finished since the host last asked (SR_PollPipelines)
    std::vector<std::string>   PsoPendingKeys;
    std::vector<std::string>   PsoEvents;                     // finished builds as report lines (SR_GetEffectCompileReport drains them)
    bool                       WarmBuilding = false;          // set around the warm up's own requests
    std::vector<int>           FxWarmQueue;                   // effect * 4 + variant (0 = pass offscreen, 1 = pass canvas, 2 = one pass plan canvas)
    bool AsyncPsoNow();                                        // true when a pipeline may be built asynchronously now
    void PumpPipelines();                                      // once per frame: finds the pipelines that finished, logs them, feeds the warm up
    void CheckPendingPipelines();                              // the finished-check alone (no frame needed): SR_PollPipelines calls it so a paused viewer finds out too
    void FeedWarmup();                                         // the warm up part of PumpPipelines
    void NotePsoBuilt(const std::string& key, double ms, const char* how, bool ok, bool warm);
    // ---- Stage 9: (1) the static result cache, (2) the preview governor. Both in Frame/PassExecutor.cpp.
    // (1) SPARKYEDIT_FX_CACHE = on (default) | still | off. What the passes BEFORE the last one of a layer made stays in a pool texture while nothing it depends on changes (the picture, the parameters / masks of
    //     those effects, the time when one of them is animated, the pass size, the pipelines). "still" keeps only what cannot change under us (still images, text, SR_AddLayerReuse), no decoder pictures.
    //     Never in an export (SR_SetFinalQuality): every exported frame is new, and the export starts with an empty cache.
    int                                   FxCacheMode = -1;       // -1 = not read yet, 0 = off, 1 = still, 2 = on
    std::vector<FxCacheEntry>             FxCache;                // per slot
    uint64_t                              SrcCounter  = 0;        // hands out Slot::SrcVer / ExtTex::Gen
    uint64_t                              EffectEpoch = 1;        // +1 whenever an effect source is registered anew (everything kept was made by the old one)
    uint64_t                              TextAtlasVer = 0;       // +1 for every SR_TextAtlasUpload: the glyph atlas changed, so every kept text picture is made again once
    uint64_t                              PassRunId   = 0;        // +1 for every PrepareChainPasses (one render of the queue)
    uint64_t                              MpCacheHits = 0, MpCacheMisses = 0, MpCacheSaved = 0, MpCacheKB = 0; // this frame (perf report)
    int  FxCacheModeNow();                                                         // SPARKYEDIT_FX_CACHE, read once
    void UnpinCache(int slot);                                                     // lets go of the slot's kept texture (it is free again)
    void UnpinAllCaches();
    // (2) The governor (preview only): when the effect GPU time (multi pass textures + the effect layers' own draws), smoothed, stays over SPARKYEDIT_FX_BUDGET_MS (default 8) for 30 measured
    //     frames, the pass resolution goes down one step (x1.0 -> x0.75 -> x0.5 of the SPARKYEDIT_FX_QUALITY size); a step comes back after 120 frames in which the bigger size is predicted to fit. SPARKYEDIT_FX_GOVERNOR=0 = off.
    //     Fed by GpuPoll (a few frames late); an export frame is never counted and never changed.
    int                                   GovEnv       = -1;      // -1 = not read yet, 0 = off, 1 = on
    float                                 GovBudgetMs  = -1.f;
    int                                   GovLevel     = 0;       // 0 = x1.0, 1 = x0.75, 2 = x0.5
    double                                GovAvgMs     = 0.0;     // smoothed effect GPU ms of the measured frames
    bool                                  GovHaveAvg   = false;
    int                                   GovOver = 0, GovUnder = 0, GovSettle = 0;
    uint64_t                              GovChanges   = 0;
    bool  GovernorOn();                                                            // SPARKYEDIT_FX_GOVERNOR, read once
    float GovernorBudgetMs();                                                      // SPARKYEDIT_FX_BUDGET_MS, read once
    float GovernorScale() const;                                                   // 1.0 / 0.75 / 0.5
    float FxQualityEffective();                                                    // what the pass size policy multiplies with: 1 in an export, else SPARKYEDIT_FX_QUALITY x the governor's step (never below 0.25)
    void  GovernorFeed(double effectMs, bool finalFrame);                          // one measured frame (GpuPoll)
    void PrepareChainPasses();                                                     // runs the non final passes of every layer with effects (before the canvas pass)
    int  AcquirePoolTex(int w, int h);                                             // index into TexPool (marked Busy), -1 when the texture could not be created
    IShaderResourceBinding* PoolSrb(int index, Slot& s);                           // g_TexA = TexPool[index], Constants = the slot's own buffer (null: could not be made)
    FxClass FxClassOf(int id) const;                                               // what the planner needs to know about a registered effect
    // ---- Stage 5 (Frame/InlinePasses.cpp): adjustment layers and isolated 3D objects run their passes INLINE in the canvas pass (their source only exists then)
    IShaderResourceBinding* PoolSrbCb(int index, IBuffer* cb);                     // like PoolSrb, for a constant buffer that is not a slot's (AdjCb, IsoCb)
    bool InlineChainWanted(const DrawCmd& d, PlanSource kind, InlineChain& ic);    // 2+ passes, nothing the inline path cannot do. False: ic.OnePass (draw the one pass with GetOnePassPso) / ic.Why (the layer does nothing this frame) say what the caller does and reports
    bool InlineChainRun(const DrawCmd& d, PlanSource kind, IShaderResourceBinding* srcSrb, float srcLayout, IBuffer* cb, InlineChain& ic); // draws the passes before the last one into pool textures (the canvas must be unbound); false = the layer does nothing this frame (ic.Why says why)
    void InlineChainEnd(InlineChain& ic);                                          // the final pass has been drawn: give its input texture back to the pool
    void DiagInlineLayer(const DrawCmd& d, size_t di, PlanSource kind, const InlineChain& ic, int fxOrd, float coverPx); // the L / P / M lines of an adjustment layer / isolated object in the EffectPerformance report

    // ---- Depth of field (Frame/DepthOfField.cpp, shaders in Shaders/DofShaders.h): built on first use, never at startup
    RefCntAutoPtr<IShader>                DofVs;
    RefCntAutoPtr<IPipelineState>         DofCocPso, DofGatherPso, DofPostPso;
    bool                                  DofPipelinesTried = false, DofPipelinesOk = false;
    RefCntAutoPtr<ITexture>               DofTex;                                     // colour + signed circle of confusion, canvas sized RGBA16F
    RefCntAutoPtr<ITexture>               DofGatherTex;                               // the gather's result: colour + the effective blur size, canvas sized RGBA16F (read by the post filter)
    RefCntAutoPtr<IShaderResourceBinding> DofCocSrb, DofGatherSrb, DofPostSrb;
    RefCntAutoPtr<IBuffer>                DofCb;
    int                                   DofW = 0, DofH = 0;
    ITexture*                             DofForDs = nullptr;                         // the depth buffer / snapshot the bindings were made for (they are made again when either is replaced)
    ITexture*                             DofForSnap = nullptr;
    bool EnsureDofPipelines();                                                       // -> Frame/DepthOfField.cpp
    bool EnsureDofTargets();                                                         // -> Frame/DepthOfField.cpp
    bool ApplyDepthOfField(ITextureView* rtv, ITextureView* dsv, const Viewport& vp, const Rect& scissor); // -> Frame/DepthOfField.cpp: false = nothing was done

    // ---- Sky clip (Frame/SkyWeather.cpp, shaders in Shaders/SkyShaders.h): built on first use, never at startup
    RefCntAutoPtr<IShader>                SkyVs;
    RefCntAutoPtr<IPipelineState>         SkyPso, WeatherPso, PrecipPso;
    RefCntAutoPtr<IShaderResourceBinding> SkyBgSrb, SkyWxSrb, SkyPrecipSrb;
    RefCntAutoPtr<IBuffer>                SkyCb;
    bool                                  SkyPipelinesTried = false, SkyPipelinesOk = false;
    ITexture*                             SkyForDs = nullptr;                         // the depth buffer the weather binding was made for (made again when the canvas is replaced)
    // Rain and snow are the expensive part of the Sky clip: they are ray marched into this SMALL target (canvas / SkyPrecipScale per axis, RGBA16F, no MSAA) and upsampled by the weather pass.
    // The scale is picked so the small target holds ~0.5 megapixel (SPARKYEDIT_WEATHER_SCALE = 1 (full resolution, the old cost) .. 4 overrides it).
    RefCntAutoPtr<ITexture>               SkyPrecipTex;
    int                                   SkyPrecipW = 0, SkyPrecipH = 0, SkyPrecipScale = 2;
    float                                 SkyPrecipUpload = 0.f;                      // what UploadSky writes into g_FxP[12].w: the scale while precipitation is drawn, else 0
    bool EnsureSkyPipelines();                                                        // -> Frame/SkyWeather.cpp
    bool EnsureWeatherTargets();                                                      // -> Frame/SkyWeather.cpp
    void UploadSky();                                                                 // -> Frame/SkyWeather.cpp
    void DrawSkyBackdrop();                                                           // -> Frame/SkyWeather.cpp
    bool ApplyWeather(ITextureView* rtv, ITextureView* dsv, const Viewport& vp, const Rect& scissor); // -> Frame/SkyWeather.cpp: false = nothing was done

    // ---- GPU text drop shadows (Frame/TextShadow.cpp, shaders in Shaders/TextShadowShaders.h)
    // Per text layer: glyph mask (union of fill and outline) -> optional spread (jump flooding distance) -> optional downsample + Gaussian -> the slot's ShadowTex.
    // All scratch textures are shared by the layers (the passes run one after the other) and only grow.
    RefCntAutoPtr<IPipelineState>         TsMaskPso, TsCopyPso, TsSeedPso, TsJfaPso, TsDilatePso, TsDownPso, TsBlurPso;
    RefCntAutoPtr<IShaderResourceBinding> TsMaskSrb, TsCopySrb, TsSeedSrb, TsJfaSrb, TsDilateSrb, TsDownSrb, TsBlurSrb;
    RefCntAutoPtr<IBuffer>                TsCb;
    RefCntAutoPtr<ITexture>               TsT[2];       // R16F scratch (mask, grown mask, downsampled / blurred)
    RefCntAutoPtr<ITexture>               TsS[2];       // RG32F scratch: jump flooding seeds (created on first use of a spread)
    RefCntAutoPtr<ITexture>               TsDummy;      // 1x1 R16F zero: bound as g_Shadow wherever a layer has no shadow
    int                                   TsTW = 0, TsTH = 0; // size of TsT
    int                                   TsSW = 0, TsSH = 0; // size of TsS
    uint64_t                              TsFrame = 0;
    bool                                  TsReady = false;   // pipelines built: SR_TextShadowSupported

    bool CreateTextShadowPipelines();                       // -> Pipelines/TextShadowPipeline.cpp
    void PrepareTextShadows();                              // -> Frame/TextShadow.cpp (before the text pre render and the canvas pass)
    bool RenderTextShadow(Slot& s, const DrawCmd& d);       // -> Frame/TextShadow.cpp
    bool EnsureTsScratch(int w, int h, bool seeds);         // -> Frame/TextShadow.cpp
    ITextureView* ShadowViewFor(const DrawCmd& d);          // -> Frame/TextShadow.cpp: what to bind as g_Shadow for this draw

    int  PickSampleCount(); // -> Pipelines/LayerPipeline.cpp
    bool CreateTextPipelines(); // -> Pipelines/LayerPipeline.cpp
    bool EnsureTextRt(Slot& s, int w, int h); // -> Frame/LayerSlots.cpp
    bool CreateViewPipelines(); // -> Pipelines/ViewPipelines.cpp
    void DrawGeo(int pass); // -> Frame/Overlay.cpp
    void DrawHud(); // -> Frame/Overlay.cpp
    bool CreateMeshPipeline(); // -> Pipelines/MeshPipeline.cpp
    bool CreateModelPipeline(); // -> Pipelines/ModelPipeline.cpp
    bool CreateMeshes(); // -> Pipelines/MeshPipeline.cpp
    void UpdateLights(); // -> Frame/Lighting.cpp
    void UpdateLightsCustom(const float* ambientRgb, const std::vector<SRLight>& lights); // -> Frame/Lighting.cpp (Stage 11 scene block lights)
    bool DrawMesh(const DrawCmd& d, const Mat4& camera); // -> Frame/DrawMesh.cpp
    bool PrepassNow = false; // DrawMesh draws the depth pre pass version (alpha test only) of the mesh / model part
    bool PrepassRan = false; // true when the depth prepass has already populated CanvasDS for the current depth span
    void RenderRtShadows(); // -> Shadows/RtFrame.cpp
    void RtSetupFrame(const std::vector<RtCaster>& casters); // -> Shadows/RtFrame.cpp
    bool IsBlendedModel(const DrawCmd& d) const
    {
        if (d.Mesh < 2 || !ModelReady || !ModelBlendPso)
            return false;
        const size_t k = (size_t)(d.Mesh - 2);
        return k < ModelParts.size() && ModelParts[k].Used && ModelParts[k].Blend;
    }
    bool EnsureCb(Slot& s); // -> Frame/LayerSlots.cpp
    bool CreatePipeline(); // -> Pipelines/LayerPipeline.cpp
    // The ONE builder of effect shaders (Pipelines/EffectPipeline.cpp): the effects of one pass in order (a head that samples its input first, the pointwise effects fused behind it) as one pixel shader.
    // Null when no effect of the request is usable; kept = bit mask (one bit per effect of the request) of the effects that are in it. Inside a pass Fetch() is the pass's input texture. Use the two wrappers below.
    IPipelineState* GetFusedPso(const int* effects, int count, FxMask* kept, bool depth, bool offscreen, bool pictureSpace);
    // The pipeline of ONE pass of a plan with two or more passes, in padded picture space. variant: 0 = into an RGBA16F texture (offscreen), 1 = onto the canvas, 2 = onto the canvas, depth tested.
    // Null when no effect of the pass is usable (or it is still compiling, Stage 8); kept = bit k set: the k-th effect of the request is in the pipeline.
    IPipelineState* GetPassPso(const int* ids, int count, int variant, FxMask* kept);
    // The pipeline of a plan with ONE pass on a layer without room around the picture (own uv, no padded picture space): that pass drawn straight onto the canvas (depth = depth tested).
    IPipelineState* GetOnePassPso(const int* ids, int count, FxMask* kept, bool depth);
    RefCntAutoPtr<IPipelineState> BuildLayerPso(const std::string& pixelSource, const char* name, std::string& error, bool depth = false, bool offscreen = false, bool async = false, TEXTURE_FORMAT offscreenFormat = TEX_FORMAT_RGBA16_FLOAT); // -> Pipelines/EffectPipeline.cpp; offscreenFormat (Stage 06): the target format of an offscreen pass (R11G11B10F pyramids of a multi pass effect); depth = depth tested + written like PsoDepth; async (Stage 8) = shaders and pipeline compile on Diligent's worker threads: the result may still be COMPILING
    IPipelineState* GetTransitionPso(int effect); // -> Pipelines/TransitionPipeline.cpp: null when unknown or it failed to compile
    IPipelineState* GetTransitionPairPso(int effect, bool* fallback = nullptr); // Stage 03: the pair pipeline of a transition (its own shader when READY, else the cross dissolve fallback; null only when even that cannot be built). -> Pipelines/TransitionPipeline.cpp
    bool EnsurePair();               // -> Frame/Canvas.cpp: the role targets, binding and constants of the pair transitions, sized like the canvas
    // -> Frame/PairComposite.cpp: both roles (mask bit 0 = leaving, bit 1 = arriving) are drawn; resolve them, bind the canvas again and run the pair pass over all of it. False = nothing drawn.
    bool CompositePair(int mask, const DrawCmd& cmd, ITextureView* canvasRtv, ITextureView* dsv, const Viewport& vp, const Rect& scissor);
    IPipelineState* GetTransitionMpPso(int effect, std::string* why = nullptr); // Stage 7: the transition as the last pass of a layer with effects (reads the texture the effects made). Null when unknown / it does not build (why = the reason)
    bool CreateBlitPipelines(); // -> Pipelines/BlitOverlayPipelines.cpp
    bool CreateOverlayPipeline(); // -> Pipelines/BlitOverlayPipelines.cpp
    void DrawOverlay(); // -> Frame/Overlay.cpp
    bool EnsureOverlayTargets(int w, int h); // -> Frame/Overlay.cpp
    bool CreateBackground(); // -> Frame/Canvas.cpp
    bool EnsureSlot(Slot& s, int w, int h, int layout); // -> Frame/LayerSlots.cpp
    bool EnsureCanvas(int w, int h); // -> Frame/Canvas.cpp
    bool EnsureAdjust();             // -> Frame/Canvas.cpp: the snapshot texture + bindings of the adjustment layers, sized like the canvas
    bool EnsureBlend();              // -> Frame/BlendComposite.cpp: the composite pipeline of the blend modes (built once; false when it cannot be, the layer is then drawn Normal)
    // -> Frame/BlendComposite.cpp: the blended layer (IsoMS / IsoRT) is mixed into the canvas by `mode` using a copy of the canvas. Leaves the canvas bound as the target. False = nothing drawn.
    bool CompositeBlend(int mode, int matteMode, bool matteCaptured, ITextureView* canvasRtv, ITextureView* dsv, const Viewport& vp, const Rect& scissor);
    bool EnsureIsoDepth();           // -> Frame/Canvas.cpp: IsoDS, the depth buffer an isolated object is drawn against (same size, format and samples as the canvas depth)
    bool EnsureIsolate();            // -> Frame/Canvas.cpp: the transparent targets + bindings of the isolated 3D objects (SR_BeginIsolate), sized like the canvas
    void RenderCanvas(); // -> Frame/RenderCanvas.cpp
    bool CanDrawDirect2D() const; // -> Frame/Present.cpp
    void DrawDirect2D(); // -> Frame/Present.cpp
    void FinishPresent(); // -> Frame/Present.cpp
    void Blit(); // -> Frame/Present.cpp
    void Draw(bool renderCanvas); // -> Frame/Present.cpp
    void WaitProducers();    // D3D12: the queue waits for the decoder to finish the pictures this frame samples [-> Api/D3D12Api.cpp]
    void SignalConsumers();  // D3D12: tells the decoder (through the consumer fence) when the GPU is done reading them [-> Api/D3D12Api.cpp]
};

inline TEXTURE_FORMAT FormatA(int layout) { return layout == SR_BGRA ? TEX_FORMAT_BGRA8_UNORM : TEX_FORMAT_R8_UNORM; }

// ---- compiled shader cache (disk)
// Compiling an effect's HLSL (FXC, on the render thread) is what made the first use of an effect freeze the app for seconds. The compiled bytecode (DXBC, reflection included) of a shader depends only on
// its source, entry point, macros, compile flags and compiler, so it is kept in %LOCALAPPDATA%\SparkyEdit\ShaderCache and, the next time the same shader is asked for (this run or a later one), the device is
// handed the bytecode instead of the source: no compile. The name of the file is a 128 bit hash of everything that decides the bytecode, so an edited effect simply gets a new file (old ones stay, they are small).
// Only plain FXC HLSL from a string is cached (no #include through a stream factory, no DXC): everything else compiles as ever. A missing / damaged / unwritable cache just means a normal compile.
// SPARKYEDIT_SHADER_CACHE=0 turns it off.
namespace ShaderCache
{
inline bool Enabled()
{
    static const bool on = GetEnvInt("SPARKYEDIT_SHADER_CACHE", 1) != 0;
    return on;
}

inline const std::string& Folder()
{
#ifdef _WIN32
    static const std::string folder = []() -> std::string {
        char  base[MAX_PATH] = {};
        DWORD n              = GetEnvironmentVariableA("LOCALAPPDATA", base, (DWORD)sizeof(base));
        if (n == 0 || n >= sizeof(base))
            return std::string();
        const std::string root = std::string(base) + "\\SparkyEdit";
        const std::string dir  = root + "\\ShaderCache";
        CreateDirectoryA(root.c_str(), nullptr);
        CreateDirectoryA(dir.c_str(), nullptr);
        return GetFileAttributesA(dir.c_str()) != INVALID_FILE_ATTRIBUTES ? dir : std::string();
    }();
    return folder;
#else
    static const std::string empty;
    return empty;
#endif
}

struct Hash128
{
    uint64_t a = 1469598103934665603ull;
    uint64_t b = 0x9E3779B97F4A7C15ull;
    void     Add(const void* data, size_t n)
    {
        const unsigned char* p = static_cast<const unsigned char*>(data);
        for (size_t i = 0; i < n; ++i)
        {
            a = (a ^ p[i]) * 1099511628211ull;
            b = (b + p[i] + 0x9E3779B97F4A7C15ull) * 0xFF51AFD7ED558CCDull;
            b ^= b >> 32;
        }
    }
    void AddU64(uint64_t v) { Add(&v, sizeof(v)); }
    void AddStr(const char* s)
    {
        const size_t n = s ? std::strlen(s) : 0;
        AddU64(n);
        Add(s, n);
    }
};

// What may be cached: HLSL from a string, compiled by FXC (the default compiler of D3D11 and D3D12), no includes.
inline bool Eligible(const ShaderCreateInfo& ci, RENDER_DEVICE_TYPE type)
{
    return Enabled() && !Folder().empty() && ci.Source != nullptr && ci.ByteCode == nullptr && ci.FilePath == nullptr && ci.pShaderSourceStreamFactory == nullptr
        && ci.ShaderCompiler != SHADER_COMPILER_DXC
        && (ci.SourceLanguage == SHADER_SOURCE_LANGUAGE_DEFAULT || ci.SourceLanguage == SHADER_SOURCE_LANGUAGE_HLSL)
        && (type == RENDER_DEVICE_TYPE_D3D11 || type == RENDER_DEVICE_TYPE_D3D12);
}

inline std::string PathOf(const ShaderCreateInfo& ci, RENDER_DEVICE_TYPE type)
{
    Hash128 h;
    h.AddStr("sparky-shader-cache-v1");
    h.AddU64((uint64_t)type);
    h.AddU64((uint64_t)ci.Desc.ShaderType);
    h.AddU64((uint64_t)ci.ShaderCompiler);
    h.AddU64((uint64_t)ci.SourceLanguage);
    h.AddU64((uint64_t)(ci.CompileFlags & ~SHADER_COMPILE_FLAG_ASYNCHRONOUS)); // async or not, the bytecode is the same
    h.AddU64(((uint64_t)ci.HLSLVersion.Major << 32) | (uint64_t)ci.HLSLVersion.Minor);
    h.AddU64(ci.LoadConstantBufferReflection ? 1 : 0);
    h.AddStr(ci.EntryPoint);
    h.AddU64(ci.Macros.Count);
    for (Uint32 i = 0; i < ci.Macros.Count && ci.Macros.Elements; ++i)
    {
        h.AddStr(ci.Macros.Elements[i].Name);
        h.AddStr(ci.Macros.Elements[i].Definition);
    }
    const size_t srcLen = ci.SourceLength != 0 ? ci.SourceLength : std::strlen(ci.Source);
    h.AddU64(srcLen);
    h.Add(ci.Source, srcLen);

    char name[64];
    std::snprintf(name, sizeof(name), "%016llx%016llx.dxbc", (unsigned long long)h.a, (unsigned long long)h.b);
    return Folder() + "\\" + name;
}

// File: "SPK1" + uint64 size + the bytecode. False = no file / not a file of ours / cut short.
inline bool Load(const std::string& path, std::vector<unsigned char>& bytecode)
{
#ifdef _WIN32
    FILE* f = nullptr;
    if (fopen_s(&f, path.c_str(), "rb") != 0 || !f)
        return false;
#else
    FILE* f = std::fopen(path.c_str(), "rb");
    if (!f)
        return false;
#endif
    bool ok = false;
    char magic[4] = {};
    uint64_t size = 0;
    if (std::fread(magic, 1, 4, f) == 4 && std::memcmp(magic, "SPK1", 4) == 0 && std::fread(&size, sizeof(size), 1, f) == 1 && size > 0 && size < (64ull << 20))
    {
        bytecode.resize((size_t)size);
        ok = std::fread(bytecode.data(), 1, bytecode.size(), f) == bytecode.size();
    }
    std::fclose(f);
    return ok;
}

inline void Store(const std::string& path, const void* bytecode, uint64_t size)
{
    if (!bytecode || size == 0)
        return;
#ifdef _WIN32
    const std::string temp = path + "." + std::to_string(GetCurrentProcessId()) + ".tmp";
    FILE*             f    = nullptr;
    if (fopen_s(&f, temp.c_str(), "wb") != 0 || !f)
        return;
    const bool ok = std::fwrite("SPK1", 1, 4, f) == 4 && std::fwrite(&size, sizeof(size), 1, f) == 1 && std::fwrite(bytecode, 1, (size_t)size, f) == (size_t)size;
    std::fclose(f);
    if (!ok || !MoveFileExA(temp.c_str(), path.c_str(), MOVEFILE_REPLACE_EXISTING))
        DeleteFileA(temp.c_str());
#else
    const std::string temp = path + ".tmp";
    FILE*             f    = std::fopen(temp.c_str(), "wb");
    if (!f)
        return;
    const bool ok = std::fwrite("SPK1", 1, 4, f) == 4 && std::fwrite(&size, sizeof(size), 1, f) == 1 && std::fwrite(bytecode, 1, (size_t)size, f) == (size_t)size;
    std::fclose(f);
    if (!ok || std::rename(temp.c_str(), path.c_str()) != 0)
        std::remove(temp.c_str());
#endif
}
} // namespace ShaderCache

// Every shader of the renderer is created through this (it replaces `Device->CreateShader(...)`): it names the shader in the crash log's stage, records the compile (thread, hash,
// time), and checks the heap before and after it, so a crash inside the compiler says WHICH shader, whether the heap was already damaged before it, and who else was compiling.
// A shader that was compiled before (this run or an earlier one) comes from the shader cache (see ShaderCache above) and is not compiled at all.
template <class DevicePtr>
inline void SparkyCreateShader(DevicePtr&& dev, const ShaderCreateInfo& ci, IShader** ppShader, IDataBlob** ppCompilerOutput = nullptr)
{
    const RENDER_DEVICE_TYPE deviceType = dev->GetDeviceInfo().Type;
    const bool               cacheable  = ShaderCache::Eligible(ci, deviceType);
    std::string              cachePath;
    if (cacheable)
    {
        cachePath = ShaderCache::PathOf(ci, deviceType);
        std::vector<unsigned char> bytecode;
        if (ShaderCache::Load(cachePath, bytecode))
        {
            ShaderCreateInfo fromCache = ci;
            fromCache.Source           = nullptr;
            fromCache.ByteCode         = bytecode.data();
            fromCache.ByteCodeSize     = bytecode.size();
            fromCache.CompileFlags &= ~SHADER_COMPILE_FLAG_ASYNCHRONOUS; // nothing to compile: it is created at once
            RefCntAutoPtr<IShader> shader;
            dev->CreateShader(fromCache, &shader);
            if (shader)
            {
                *ppShader = shader.Detach();
                return;
            }
#ifdef _WIN32
            DeleteFileA(cachePath.c_str()); // damaged or from an incompatible build: compile it again below, the file is replaced
#else
            std::remove(cachePath.c_str());
#endif
        }
    }

    const char*       prevStage = g_stage;
    thread_local char stageBuf[140];
    char              label[200];
    std::snprintf(stageBuf, sizeof(stageBuf), "compile shader '%s'", ci.Desc.Name ? ci.Desc.Name : "?");
    g_stage = stageBuf;
    std::snprintf(label, sizeof(label), "before %s", stageBuf);
    DiagHeapCheck(label, false);
    const int slot = DiagCompileBegin(ci.Desc.Name, ci.Source, ci.ShaderCompiler == SHADER_COMPILER_DXC);
    dev->CreateShader(ci, ppShader, ppCompilerOutput);
    DiagCompileEnd(slot);
    std::snprintf(label, sizeof(label), "after %s", stageBuf);
    DiagHeapCheck(label, false);
    g_stage = prevStage;

    // Keep the bytecode of a shader that compiled (a shader still compiling on a worker thread, or one that failed, has none yet: it is not kept)
    if (cacheable && ppShader && *ppShader && (*ppShader)->GetStatus(false) == SHADER_STATUS_READY)
    {
        const void* code = nullptr;
        Uint64      size = 0;
        (*ppShader)->GetBytecode(&code, size);
        ShaderCache::Store(cachePath, code, size);
    }
}

// Imported model parts: builds the ray tracing geometry (BLAS / cut out alpha) of one part now, or of every part that was uploaded while shadows were off. -> Api/Models.cpp
void RtBuildPartGeometry(SRRenderer* r, int id, const float* verts, int vertexCount, const uint32_t* indices, int indexCount, const unsigned char* rgba, int texW, int texH);
void RtBuildPendingGeometry(SRRenderer* r);

// Shared by SR_Create, SR_CreateShared, SR_CreateD3D12Shared and SR_CreateVulkanShared. hostDevice != null: attach to that ID3D11Device* (D3D11 only) instead of creating one.
SRRenderer* CreateImpl(void* hwnd, uint32_t width, uint32_t height, int backend, void* hostDevice, bool processD3D12 = false, void* display = nullptr); // -> Api/Lifecycle.cpp
