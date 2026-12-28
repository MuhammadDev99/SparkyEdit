// SceneRenderer: a thin flat-C layer over Diligent Engine, called from C# through P/Invoke.
// Matrices are 16 floats in System.Numerics order (row-major, row-vector convention: worldPos = v * M).
#pragma once
#include <stdint.h>

#if defined(_WIN32)
#    define SR_API extern "C" __declspec(dllexport)
#else
#    define SR_API extern "C" __attribute__((visibility("default")))
#endif

struct SRRenderer;

enum SRBackend { SR_D3D11 = 0, SR_D3D12 = 1, SR_VULKAN = 2 };
enum SRLayout  { SR_BGRA = 0, SR_NV12 = 1, SR_I420 = 2 }; // same numbers as PictureLayout on the C# side

// Creates the device, context and swap chain for the window. Returns null on failure: SR_LastError() says why.
SR_API SRRenderer* SR_Create(void* hwnd, uint32_t width, uint32_t height, int backend);
// Same, for D3D11 only, but attaches to an existing ID3D11Device* (the VideoDecoder.dll's, see GpuVideoDecoder.D3D11Device) instead of creating
// one, so decoded textures can be drawn with no copy (SR_AddLayerTexture). The device must have been created with VIDEO_SUPPORT and
// BGRA_SUPPORT (the decoder does that). Multithread protection is switched on for it. The caller keeps the device alive for the renderer's life.
SR_API SRRenderer* SR_CreateShared(void* hwnd, uint32_t width, uint32_t height, void* d3d11Device);
SR_API void        SR_Destroy(SRRenderer* r);
SR_API const char* SR_LastError();

// ---- Direct3D 12 with zero-copy video (the decoder stays on D3D11VA; its pictures are shared with D3D12 through NT handles + fences) ----
// 1. SR_InitD3D12(vd_adapter_luid(d), vd_shared_fence_handle(d)): one process-wide D3D12 device on the decoder's GPU. 0 = not possible, stay on D3D11.
// 2. vd_set_consumer_fence(d, SR_ConsumerFenceHandle()): lets the decoder wait for frames that still read its pictures before it overwrites them.
// 3. SR_CreateD3D12Shared per window, SR_AddLayerSharedEx per decoder picture, SR_AddLayerTexture(Ex) per still image (SR_TextureCreate).
// 4. After every SR_EndFrame: v = SR_LastConsumerValue(); if it changed, vd_consumer_submitted(d, v).
SR_API int         SR_InitD3D12(uint64_t adapterLuid, void* decoderFenceHandle);
SR_API void*       SR_ConsumerFenceHandle();
SR_API uint64_t    SR_LastConsumerValue();
SR_API SRRenderer* SR_CreateD3D12Shared(void* hwnd, uint32_t width, uint32_t height);
SR_API int         SR_InitVulkan();
SR_API SRRenderer* SR_CreateVulkanShared(void* display, void* windowHandle, uint32_t width, uint32_t height);
// Decoder picture on a D3D12 renderer. sharedId is GpuVideoFrame.RgbId (cache key), flags: 1 = straight alpha, 2 = depth tested 3D picture.
SR_API int         SR_AddLayerSharedEx(SRRenderer* r, int slot, void* sharedHandle, uint64_t sharedId, uint64_t fenceValue, const float* model, float opacity, int flags);
// Still image texture for D3D12 renderers (BGRA8, mips, pixels are copied). The returned ITexture* is what SR_AddLayerTexture* takes on a D3D12 renderer.
SR_API void*       SR_TextureCreate(int width, int height, int levels, const void* const* pixels, const int* pitches);
SR_API void        SR_TextureRelease(void* texture);

SR_API void SR_Resize(SRRenderer* r, uint32_t width, uint32_t height);
SR_API void SR_SetOutputSize(SRRenderer* r, uint32_t width, uint32_t height); // visible top-left part of the swap chain, 0 = all (Linux oversized surfaces)

// One frame = SR_BeginFrame, SR_AddLayer for every layer (bottom first), SR_EndFrame (draws + presents).
// canvasWidth x canvasHeight is the project's RESOLUTION: the layers are rasterized into an offscreen texture of exactly that many pixels,
// which is then letterboxed into the window (nearest neighbour when enlarged, linear when shrunk). So 192x108 really looks like 192x108.
SR_API void SR_BeginFrame(SRRenderer* r, int canvasWidth, int canvasHeight);
// Uploads the picture into the layer's slot and queues the draw. `model` = 16 floats (unit quad +-0.5 -> world). Returns 0 on failure.
SR_API int  SR_AddLayer(SRRenderer* r, int slot, const void* pixels, int width, int height, int layout, const float* model, float opacity);
// Same, for a slot that already holds the picture (same size and layout): no upload. Returns 0 when the slot cannot be reused.
SR_API int  SR_AddLayerReuse(SRRenderer* r, int slot, int width, int height, int layout, const float* model, float opacity);
// Zero-copy: queues a draw of a decoder RGB texture (ID3D11Texture2D*, GpuVideoFrame.RgbTexture). Only for a renderer from SR_CreateShared.
// Nothing is uploaded; the pointer is borrowed, so draw it within this frame (before the decoder produces RingSize newer pictures of the clip).
SR_API int  SR_AddLayerTexture(SRRenderer* r, int slot, void* d3d11Texture2D, const float* model, float opacity);
// Same, for a texture with its own straight alpha (BGRA): transparent pixels stay transparent (the built-in 3D objects use this).
SR_API int  SR_AddLayerTextureAlpha(SRRenderer* r, int slot, void* d3d11Texture2D, const float* model, float opacity);
// Frees the wrappers of decoder textures. Call when clips are released / the project closes, and before the decoder is destroyed.
SR_API void SR_ReleaseExternalTextures(SRRenderer* r);
SR_API void SR_EndFrame(SRRenderer* r);

// Adjustment layer: no picture. Everything queued BEFORE it (the 3D scene, then the 2D layers below it) is copied and drawn back through the effect chain SR_SetLastDrawEffects gives it, mixed in by
// opacity. Queue it where it sits among the 2D layers. Meshes / models / 3D pictures queued after it are not affected (the host queues the 3D scene first). Not drawn in the scene view.
SR_API int  SR_AddAdjustment(SRRenderer* r, float opacity);

// Isolated 3D object: SR_BeginIsolate, then the SR_AddMesh* / SR_AddModelPart* draws of ONE object, then SR_EndIsolate, then SR_SetLastDrawEffects (and the masks) with the effect chain the object carries.
// The object is drawn into its own transparent canvas-sized target (depth tested against the canvas depth buffer, so what is in front still hides it), that target goes through the effect chain
// (the chain sees a canvas sized picture: uv 0..1 = the whole canvas, transparent outside the object) and is blended back over the canvas. Used for Motion Blur on cubes, spheres and imported models.
// Without a usable effect, in the scene view, or when the targets cannot be made, the object is simply drawn as usual. Returns 0 when the renderer is missing.
SR_API int  SR_BeginIsolate(SRRenderer* r);
SR_API int  SR_EndIsolate(SRRenderer* r);

// Draws the last frame again (after a resize): only scales the existing canvas texture into the window, the layers are not drawn again.
SR_API void SR_Redraw(SRRenderer* r);
// Black; frees the layer textures.
SR_API void SR_Clear(SRRenderer* r);

// Copies the finished canvas (the project-resolution picture: no letterbox, no viewer overlay) to the CPU. Used by the export and by Copy Frame.
// dst = BGRA8, top row first, dstPitch bytes per row (>= width * 4), dstCapacity = size of dst in bytes. dst null: only reports the canvas size.
// Waits for the GPU (it is a readback), so call it once per exported frame, never per displayed frame. Returns 1 on success, 0 when there is no finished canvas,
// the device is lost or the buffer is too small (SR_LastError says why).
SR_API int SR_ReadCanvas(SRRenderer* r, uint8_t* dst, int dstPitch, int dstCapacity, int* width, int* height);
// Copies the finished canvas GPU-to-GPU into a new ref-counted ITexture* (for nested sequences on D3D12 / Vulkan). Caller frees with SR_TextureRelease. Returns nullptr on D3D11 shared mode or error.
SR_API void* SR_CopyCanvasToTexture(SRRenderer* r, int* width, int* height);
// Pipelined 3-slot async readback for export. format: 0 = BGRA8, 1 = NV12 (BT.709 TV range, GPU downscaled to outW x outH).
// SR_ReadCanvasBegin queues the copy (+ NV12 convert) and signals a fence without waiting for idle. Returns slot index 0..2, or -1 on error.
SR_API int  SR_ReadCanvasBegin(SRRenderer* r, int format, int outW, int outH, int* actualW, int* actualH);
// Waits ONLY on the fence for `slot`, maps its staging texture(s), copies tightly packed pixels into `dst`, and frees the slot. Returns 1 on success, 0 on error.
SR_API int  SR_ReadCanvasFinish(SRRenderer* r, int slot, uint8_t* dst, int dstCapacity);
// Waits for any in-flight async readback slots and releases staging/NV12 conversion resources.
SR_API void SR_ReadCanvasReset(SRRenderer* r);
SR_API void SR_SetCaptureBackBuffer(SRRenderer* r, int enabled);
SR_API int  SR_ReadBackBuffer(SRRenderer* r, uint8_t* dst, int dstPitch, int dstCapacity, int* width, int* height);

// Viewer overlay (on-screen controls): solid coloured quads drawn in WINDOW PIXELS on top of the letterboxed canvas, every time the window is
// presented (SR_EndFrame, SR_Redraw, SR_Clear), so the controls survive a resize and playback with no extra call. Not part of the canvas
// texture: an overlay never reaches an export. `quads` = count * 12 floats: x0 y0 x1 y1 x2 y2 x3 y3 (corners in order, window pixels,
// origin top left) then r g b a (straight alpha, 0..1). count 0 (or null) removes the overlay. The data is copied.
SR_API void SR_SetOverlay(SRRenderer* r, const float* quads, int count);

// Viewer zoom / pan of the 2D canvas: after the letterbox fit the canvas is scaled by `zoom` about its centre (1 = fit the window) and moved by (panX, panY)
// WINDOW pixels. Takes effect with the next presented frame (SR_Redraw to show it at once). The host mirrors the same maths (ViewerGizmo.Letterbox).
SR_API void SR_SetViewTransform(SRRenderer* r, float zoom, float panX, float panY);

// ---------------------------------------------------------------- 3D (meshes, camera, lights) ----------------------------------------------------------------
// Flat layers (above) are painter's-order quads. Meshes are real geometry: lit, and depth-tested against each other. Draws keep the order they were
// added in; a flat layer drawn after a mesh covers it, a mesh drawn after a flat layer covers it. Everything is optional: SR_MeshSupported says whether
// the mesh pipeline could be built (otherwise the host keeps drawing its own picture of the object as a flat layer).
enum SRMesh { SR_MESH_CUBE = 0, SR_MESH_SPHERE = 1 };

// One light. Vectors are in WORLD space (X right, Y up, Z toward the viewer).
//   VecType[0..2]: type 0 (directional) = the direction TOWARD the light; type 1 (point) = its position.   VecType[3]: the type (0 or 1).
//   ColorIntensity[0..2]: colour, [3]: intensity (the colour is multiplied by it).   RangePad[0]: range of a point light, world units (0 = none).   RangePad[1]: 1 = this light may cast shadows (0 = never). Shadows are ray traced: every light that may casts.
// At most 8 lights are used.
struct SRLight
{
    float VecType[4];
    float ColorIntensity[4];
    float RangePad[4];
};

SR_API int         SR_MeshSupported(SRRenderer* r);
SR_API const char* SR_MeshError(SRRenderer* r); // why the mesh pipeline could not be built ("" when it could)

// perspectiveDistance 0 = orthographic; > 0 = perspective camera on +Z, this far from the z = 0 plane. Keeps its value until changed.
SR_API void SR_SetCamera(SRRenderer* r, float perspectiveDistance);

// Depth of field of the camera (perspective only; ignored while perspectiveDistance is 0 and in the scene view). Keeps its values until changed.
//   enabled: 1 = on. focusDistance: distance of the plane in focus from the camera, world units. amount: 0..100, how blurred out of focus gets (100 = a blur radius of 3 % of the canvas
//   height for the farthest background). What is closer than the focus plane is blurred as well, and spreads over the sharp picture behind it (near field blur).
//   The 3D scene (meshes, models, 3D pictures, particles) is blurred by its depth; flat 2D layers over it stay sharp. Needs a readable depth buffer: the canvas is made again once when it was made without.
SR_API void SR_SetDepthOfField(SRRenderer* r, int enabled, float focusDistance, float amount);

// The Sky clip: a procedural sky behind everything (replaces the flat clear colour, also in the scene view) plus fog, rain and snow drawn over the 3D scene.
//   enabled: 1 = on, 0 = off (the plain clear colour). packed: `floatCount` (>= 56) floats = 14 float4, the layout of SceneSky.Pack on the C# side (documented in Shaders/SkyShaders.h).
//   Keeps its values until changed. The weather needs a readable depth buffer: the canvas is made again once when it was made without.
SR_API void SR_SetSky(SRRenderer* r, int enabled, const float* packed, int floatCount);

// Scene lighting for the meshes: ambientRgb = 3 floats (or null: unchanged), lights = `count` SRLights (count 0 = unlit apart from ambient). Replaces the previous lights.
SR_API void SR_SetLights(SRRenderer* r, const float* ambientRgb, const SRLight* lights, int count);

// Switches shadows on / off. strength 0..1 = how much of the light a shadowed point loses (1 = the shadow is as dark as the ambient light leaves it). Keeps its value until changed.
// Shadows are RAY TRACED ONLY. There is no shadow map anywhere in the renderer and nothing falls back to one.
// Every mesh / imported model part that is not see-through (opacity >= 0.5, not an alpha blended material) casts and receives; flat pictures do neither.
// Ray traced shadows (the Sun and the bulbs): with Direct3D 12 and a GPU with inline ray tracing (DXR 1.1: RTX, RDNA2 and newer) the receivers trace a ray from every lit pixel to the Sun with the RT
// cores (pixel sharp, no resolution limit; the Softness setting widens the penumbra with a cone of rays). SR_RayTracedShadowsSupported says
// whether that path exists on this renderer; where it is unavailable (Direct3D 11, a GPU without DXR 1.1, SPARKYEDIT_RT_SHADOWS=0, or the TLAS could not be built) NOTHING casts a shadow.
// BULBS (point lights) are ray traced the same way: every Light with RangePad[1] = 1 traces rays from each lit pixel to its glowing ball (a point at Softness 0, a ball of up to 3% of
// its Range in radius at Softness 1, so the penumbra widens with the distance from the caster), against the same TLAS. Rays stop at the bulb, so nothing behind it shadows anything.
// Cut out (alpha tested) model parts (grass sprites, leaves, fences) are in the TLAS like everything else: the ray query tests their alpha texel by texel (RtCutoutPack.h).
// Alpha blended (glass) model parts cast no shadow. SPARKYEDIT_RT_SHADOWS=0 in the environment switches the whole path off (sun AND bulbs).
SR_API int  SR_RayTracedShadowsSupported(SRRenderer* r);
SR_API const char* SR_RayTracedShadowsStatus(SRRenderer* r);
SR_API void        SR_SetRayTracedShadowsMode(SRRenderer* r, int mode); // measuring variants of the ray traced sun, 0 = as shipped (see SRRenderer::RtMode)
SR_API const char* SR_RayTracedShadowsBench(SRRenderer* r);             // one line for the perf log: variant, TLAS content, canvas size, MSAA
SR_API const char* SR_RayTracedShadowsFrameInfo(SRRenderer* r); // one line: this frame's ray traced sun shadow decision and why (for the log) // why the ray traced sun shadow is on / off (text)
SR_API void SR_SetRayTracedShadows(SRRenderer* r, int enabled);
SR_API void SR_SetShadows(SRRenderer* r, int enabled, float strength);
SR_API void SR_SetShadowTypes(SRRenderer* r, int sunType, int lightType); // 0 = RaytracedShadows, 1 = NormalShadows
SR_API void SR_SetContactHardeningShadows(SRRenderer* r, int enabled); // the ray traced sun's shadow edge stays sharp at the contact and softens with distance (Scene Settings toggle): 1 on, 0 off
SR_API void SR_SetBulbShadows(SRRenderer* r, int enabled, int maxBulbs, int highQuality, int foliage, int raysPerPixel); // ray traced bulb shadows (Scene Settings): on/off, bulbs traced at once 1..7, highQuality -1 = follow the RTX quality slider (0 half / 1 full resolution), leaves + grass cast, rays per pixel 1..4
// Fidelity of the lighting, the same for every light and object. Keeps its values until changed; call between frames.
//   shadowSoftness:   0..1, the width of the shadow edge (0 = a hard edge, one ray).
//   shadowBias:       0.1..4, multiplies the offset the rays start from (1 = default).
//   specular:         0..3, multiplies every specular highlight (0 = matte, 1 = default).
SR_API void SR_SetFidelity(SRRenderer* r, float shadowSoftness, float shadowBias, float specular);

// Culling distance of the Scene Viewer's free camera (world units, 0 = off; keeps its value until changed). Meshes and model parts that lie completely
// farther than this from the camera are not drawn. The host also uses it as
// the camera's far clip plane. No effect on the camera viewer / the final render.
SR_API void SR_SetCullDistance(SRRenderer* r, float distance);
// Viewer letterbox surround RGB (outside the canvas). Defaults to dark grey (0.22, 0.22, 0.24).
SR_API void SR_SetSurroundColor(SRRenderer* r, float rVal, float gVal, float bVal);
// Scene Viewer only: present interval of the free camera. 0 = no vsync (uncapped, for measuring), 1 = vsync, -1 = the default (vsync unless SPARKYEDIT_VIEW_PRESENT_INTERVAL says otherwise).
SR_API void SR_SetViewPresentInterval(SRRenderer* r, int interval);
// Scene Viewer: 1 while the last Present is still running on the presenter thread (SR_EndFrame / SR_Redraw would draw nothing), else 0.
SR_API int SR_PresentBusy(SRRenderer* r);
// Scene Viewer only: 1 = a draw that starts while the last Present is still running renders the scene anyway (and waits for the GPU) but skips the blit + Present, so the draw rate is not
// tied to the display's refresh rate (the uncapped viewer). 0 = such a draw is skipped (default).
SR_API void SR_SetViewDrawWhilePresenting(SRRenderer* r, int on);
SR_API void SR_AsyncPresentStats(SRRenderer* r, double* sumMs, double* maxMs, int* count);
// Camera viewer: 1 = present the next frames on the presenter thread (outside the host's render lock), 0 = synchronously. SR_WaitPresentIdle: wait (<= ms, no lock taken) for the last such Present; 1 = idle.
SR_API void SR_AsyncPresentDiag(SRRenderer* r, double* v24); // presenter thread diagnostics (24 doubles), then reset
SR_API void SR_SetAsyncPresent(SRRenderer* r, int on);
// Camera viewer: 1 = draw only into the canvas texture (nothing reaches the window), 0 = normal. For background reads of other frames (Track).
SR_API void SR_SetOffscreen(SRRenderer* r, int on);
// Export: 1 = the frames drawn from now on are the FINAL render: the effect passes of the chain run at the source's own size, never reduced. 0 = preview (pass size follows the layer's size on the canvas).
SR_API void SR_SetFinalQuality(SRRenderer* r, int on);
SR_API int SR_WaitPresentIdle(SRRenderer* r, int ms);

// Queues a mesh. world = 16 floats, the object's world matrix (unit cube: edge 1, unit sphere: diameter 1, both centred). NO perspective in it: the camera is applied here.
SR_API int SR_AddMesh(SRRenderer* r, int mesh, const float* world, float opacity);

// Same as SR_AddMesh, with a corner pin: corners = 24 floats, the 8 corners of the mesh's box (x, y, z) where they end up in the mesh's own space (box = -0.5..0.5).
// Order: front face (z = +0.5) top left, top right, bottom right, bottom left, then the back face (z = -0.5) in the same order.
SR_API int SR_AddMeshWarped(SRRenderer* r, int mesh, const float* world, float opacity, const float* corners);

// Same as SR_AddLayerTexture with flags: 1 = the picture's own straight alpha shapes the layer, 2 = the picture lives in the 3D scene: it is depth tested
// against the meshes (and the other 3D pictures) instead of being painted over them in order. 4 (together with 2) = a soft edged picture (a particle emitter's): depth tested but
// never written, so its faint rim does not hide what is drawn behind it afterwards (no dark halo).
SR_API int SR_AddLayerTextureEx(SRRenderer* r, int slot, void* d3d11Texture2D, const float* model, float opacity, int flags);

// ---------------------------------------------------------------- scene view (free camera) ----------------------------------------------------------------
// The Scene Viewer window (Unity-style scene window) uses a renderer of its own, made with SR_CreateShared like the camera viewer's. Once SR_SetViewCamera has
// been given a matrix the renderer no longer draws "the project canvas letterboxed into the window": it draws the WORLD seen by a free camera, straight into
// the whole window (at window resolution, MSAA + depth buffer). Layers and meshes are queued exactly as before (SR_BeginFrame / SR_AddMesh / SR_AddLayerTextureEx
// / SR_EndFrame); in this mode every picture is a depth tested world quad and `model` is the layer's real world matrix (no perspective folded in).
// Every SR_EndFrame draws the queued draws again, so a camera that moved can be shown without queueing anything.

// viewProj = 16 floats, world -> clip (row-vector convention, depth 0 = near .. 1 = far, same as System.Numerics.Matrix4x4.CreateLookAt * CreatePerspectiveFieldOfView).
// eye = 3 floats, the camera position (the meshes' specular light needs it). clearRgb = 3 floats (or null: unchanged). viewProj null switches the mode off.
SR_API void SR_SetViewCamera(SRRenderer* r, const float* viewProj, const float* eye, const float* clearRgb);

// Where the time of the LAST frame went (CPU side, milliseconds), for the stutter diagnostics of the Scene Viewer. The GPU runs behind the CPU, so a draw is only
// "submitted" here; what the GPU really needs shows up as a long PresentMs (the swap chain waits for it / for the display) or, with SPARKYEDIT_GPU_WAIT=1, as WaitMs.
//   ShadowMs: the ray tracing setup (gathering the casters, updating the TLAS).  CanvasMs: the whole scene pass INCLUDING ShadowMs.  OverlayMs: HUD / geometry / overlay drawn over the scene.
//   PresentMs: Swap->Present (blocks on vsync with a present interval of 1).  WaitMs: WaitForIdle after the present (only with SPARKYEDIT_GPU_WAIT=1, else 0).
//   TotalMs: the whole SR_EndFrame / SR_Redraw call.  Draws: queued draw commands.
struct SRFrameStats
{
    double ShadowMs;
    double CanvasMs;
    double OverlayMs;
    double PresentMs;
    double WaitMs;
    double TotalMs;
    int    Draws;
    int    ViewActive;

    // ---- GPU side (timestamp queries, read back a few frames late, so these describe a frame a moment ago) ----
    //   GpuState: 0 = this GPU / backend cannot take timestamps (or SPARKYEDIT_GPU_TIMING=0), 1 = no result yet, 2 = the numbers below are valid.
    //   GpuShadowMs: the ray tracing setup on the GPU (the TLAS build).  GpuSceneMs: the scene pass (meshes, models, flat layers, resolve), which holds the shadow mask
    //   pass and every pixel's rays.  GpuBlitMs: HUD / overlay / blit into the window.  GpuTotalMs: the three added up (the GPU time of the frame, without idle gaps).
    double GpuShadowMs;
    double GpuSceneMs;
    double GpuBlitMs;
    double GpuTotalMs;
    int    GpuState;
    // ---- what the ray traced shadows did in the last frame ----
    int    ShadowActive;      // 1: shadows were traced this frame
    int    ShadowLight;       // 0 none, 1 sun, 2 bulbs only
    int    ShadowCasters;     // opaque casters handed to the ray tracing this frame (the struct is 104 bytes: the C# FrameStats must have the same size)
};
SR_API void SR_GetFrameStats(SRRenderer* r, SRFrameStats* out);

// Nanosecond time of every phase of the shadow work (see ShadowPerf.h), per renderer, summed since the renderer was made. The host reads it about once per second and
// logs the difference (group "ShadowPerformance" of the SparkyLogger).
//   SR_ShadowPerfCount: number of phases. SR_ShadowPerfName: the name of phase i. SR_ShadowPerfCpuShadowCount: the first N phases are CPU shadow phases (leaves, they add up to the CPU shadow time).
//   SR_ShadowPerfRead: fills ns[i] / calls[i] for up to `capacity` phases, returns how many it wrote.
SR_API int         SR_ShadowPerfCount();
SR_API const char* SR_ShadowPerfName(int phase);
SR_API int         SR_ShadowPerfCpuShadowCount();
SR_API int         SR_ShadowPerfRead(SRRenderer* r, uint64_t* ns, uint64_t* calls, int capacity);
// The phases form a TREE (ShadowPerf.h): SR_ShadowPerfParent = the phase that contains phase i (-1 = a root), SR_ShadowPerfKind = 0 CPU time, 1 GPU time, 2 counter (not a time), 3 only counts,
// SR_ShadowPerfInCpuSum = 1 when phase i is one of the original leaves of "cpu shadow sum", SR_ShadowPerfDesc = what the phase measures.
SR_API int         SR_ShadowPerfParent(int phase);
SR_API int         SR_ShadowPerfKind(int phase);
SR_API int         SR_ShadowPerfInCpuSum(int phase);
SR_API const char* SR_ShadowPerfDesc(int phase);
// The biggest single sample of every phase since the last call (nanoseconds; counters: the biggest value); reading resets it. Returns how many it wrote.
SR_API int         SR_ShadowPerfReadMax(SRRenderer* r, uint64_t* maxNs, int capacity);
// Shadow cost accounting (host log block [ShadowCost]):
//   SR_ShadowPerfCategory: 0 scene, 1 shadow exclusive, 2 shadow shared (see ShadowPerf.h).
//   SR_ShadowPerfReadState: the GPU phases of one shadow state (0 off, 1 pre pass only, 2 full): ns / calls totals, maxNs = biggest sample since the last call (resets). Returns phases written.
//   SR_ShadowPerfReadHist: sample histogram of one GPU phase in one state (128 buckets, 4 per octave, bucket b starts at 1 us * 2^((b - 1) / 4)). Returns buckets written.
//   SR_SetShadowCostForce: -1 follow the settings, 0 off, 1 pre pass only, 2 full (the host's A/B mode). SR_GetShadowCostState: state of the last frame.
SR_API int         SR_ShadowPerfCategory(int phase);
SR_API int         SR_ShadowPerfReadState(SRRenderer* r, int state, uint64_t* ns, uint64_t* calls, uint64_t* maxNs, int capacity);
SR_API int         SR_ShadowPerfReadHist(SRRenderer* r, int state, int phase, uint32_t* buckets, int capacity);
SR_API void        SR_SetShadowCostForce(SRRenderer* r, int state);
SR_API int         SR_GetShadowCostState(SRRenderer* r);
// What one timer costs on this machine in nanoseconds (the noise floor of the CPU numbers).
SR_API double      SR_ShadowPerfTimerCostNs();
// Per draw GPU profile (SPARKYEDIT_SHADOW_PERF_DRAWS=1): the slowest draws since the last call, by average GPU time per sample. Fills up to `capacity` entries of
// mesh (0 cube, 1 sphere, 2 + n model part n), pass (0 depth pre pass, 1 colour), cls (0 built-in, 1 model part, 2 cut out model part), tris, ns (sum), calls (samples), maxNs. Resets the table.
SR_API int         SR_ShadowPerfTopDraws(SRRenderer* r, int capacity, int* mesh, int* pass, int* cls, uint32_t* tris, uint64_t* ns, uint64_t* calls, uint64_t* maxNs);
// The effect chain report: one line per flat layer that carries shader effects, from a frame within the last ~30 (see SRRenderer::FxDiag for the line format). Empty when no layer had effects.
// The pointer is valid until the next frame; the host copies it at once.
SR_API const char* SR_GetEffectChainDiag(SRRenderer* r);
// The classification of every registered shader effect (multi pass plan, Stage 1): one line per effect, "id=5 samples=1 fetchCalls=9 pad=0 anim=0 host=0 pointwiseMarker=0" (+ " WARNING: ..."),
// sorted by id, then a last line "SUMMARY registered=47 samples=27 pointwise=20 ...". The pointer is valid until the next call; the host copies it at once.
SR_API const char* SR_GetEffectClassReport(SRRenderer* r);
// Stage 8 of the multi pass plan: asynchronous effect pipelines.
// SR_SetAsyncPipelines(1): the pipelines of a NEW effect combination compile on worker threads; a layer is drawn without those effects until they are ready (never with a slower shader, never by blocking the
// frame). The host switches it on for the viewer's renderer only. SPARKYEDIT_FX_ASYNC=0 turns it off for everybody. The export always compiles on the spot and waits.
SR_API void        SR_SetAsyncPipelines(SRRenderer* r, int on);
// How many pipelines finished compiling (ready or failed) since the last call. Call it after each frame: when it is > 0 a frame that was drawn without an effect has to be drawn again.
SR_API int         SR_PollPipelines(SRRenderer* r);
// How many asynchronous pipelines are still compiling. While it is > 0 the host keeps calling SR_PollPipelines (even with no frame being rendered, e.g. a paused viewer): that finds the finished ones.
SR_API int         SR_PendingPipelines(SRRenderer* r);
// The compile report: one line "C key=<transition|effect,effect|variant> ms=<n> how=<sync|async|waited> warm=<0|1> ok=<0|1>" per pipeline that finished since the last call, then a last line
// "S pending=<n> held=<n>". Drains the report. The pointer is valid until the next call; the host copies it at once.
SR_API const char* SR_GetEffectCompileReport(SRRenderer* r);

// Extra geometry of the scene view, drawn after the queued draws, already projected by the host: `count` vertices of 8 floats = clip x y z w, then r g b a
// (straight alpha), as a triangle list. pass 0: depth tested against the scene (grid, camera frame); pass 1: always on top (gizmos, selection boxes, pin cage).
// The data is copied. count 0 (or null) clears the pass.
SR_API void SR_SetViewGeometry(SRRenderer* r, int pass, const float* verts, int count);

// A picture drawn over everything in WINDOW PIXELS (the toolbar and the info cards of the scene view: the host rasterizes the text itself).
// id 0..7. bgra = w * h * 4 bytes, B G R A with STRAIGHT alpha, origin top left (null: only move the picture that is already there). w 0 removes the picture.
SR_API void SR_SetHudImage(SRRenderer* r, int id, const unsigned char* bgra, int w, int h, int x, int y);

// ---------------------------------------------------------------- GPU particles (smoke, fire, sparks ...) ----------------------------------------------------------------
// A cloud of particles drawn on the GPU as camera facing billboards of a procedural puff (no texture, no CPU rasterizing): one instanced draw per cloud, depth tested against the 3D scene
// (meshes, models, 3D pictures), alpha blended or additive, never writes depth. The host computes WHERE every particle is (world space) and how it looks; the shader draws the soft cloudy puff.
// The renderer sorts the particles of a cloud far to near for the camera it is drawing with (the scene view's camera may move without anything being queued again).
// Clouds are drawn after everything opaque of the 3D scene, in the order they were queued (the host queues the 3D scene farthest first).
struct SRParticle
{
    float PosRadius[4];   // xyz: centre in WORLD space (same space as SR_AddMesh's world matrices), w: radius in world units
    float RotAlphaTex[4]; // x: turn of the puff's cloudy detail (radians), y: alpha 0..1 (already faded in / out), zw: random offset into the puff's noise (0..1)
    float Color[4];       // rgb: colour 0..1 (straight), w: unused
    float Motion[4];      // xyz: the particle's velocity in WORLD space (only its direction counts), w: length of the puff along that direction as a multiple of its radius (1 or less = round puff, above 1 = a streak: rain, sparks)
};

// 1 when the particle pipelines could be built on this renderer (otherwise the host keeps drawing the CPU picture of the emitter as a flat layer)
SR_API int SR_ParticlesSupported(SRRenderer* r);

// sizeof(SRParticle): the host checks it before it queues a cloud, so a host and a DLL that disagree about the struct (an older DLL) never read each other's memory
SR_API int SR_ParticleStride();

// Queues a cloud of `count` particles. softnessExponent: falloff of a puff from its middle (bigger = softer, tighter core), wispiness 0..1: how much cloudy detail breaks up the puff,
// additive 1: light adds up where particles overlap (fire, sparks, magic), 0: they cover each other. opacity 0..1 multiplies every particle. Returns 0 on failure.
SR_API int SR_AddParticles(SRRenderer* r, const SRParticle* particles, int count, float softnessExponent, float wispiness, int additive, float opacity);

// GPU DRIVEN EMITTER: the same puffs as SR_AddParticles, but nothing per particle is made, sorted or uploaded by the host. The host sends the emitter itself (SREmitter: a matrix and a few dozen numbers, 240 bytes)
// and the vertex shader works out every particle from its instance number in closed form (Shaders/ParticleShaders.h, kEmitterVS), then draws it. There is no sorting: the particles are blended in the
// order they were born (oldest first), exactly like the flat picture. The layout is shared with the C# NativeEmitter (DiligentRenderer.cs): keep both in step.
struct SREmitter
{
    float        World[16];   // emitter space -> world, row vectors (a System.Numerics.Matrix4x4 as is)
    unsigned int Idx[4];      // first particle number, how many, seed, shape (0 point, 1 line, 2 disc, 3 box)
    float        Time[4];     // seconds since the emitter started (prewarm included), 1 / rate, lifetime, lifetime variation
    float        Emit[4];     // xyz: centre (emitter space), w: width
    float        Emit2[4];    // height, depth, drag, turbulence
    float        Air[4];      // xyz: terminal velocity, w: turbulence scale
    float        Axis[4];     // xyz: launch axis, w: cos of the cone's half angle
    float        Side[4];     // xyz: across the axis, w: turbulence time
    float        Motion[4];   // speed, speed variation, size at birth, size at death
    float        Look[4];     // size variation, opacity, fade in, fade out
    float        Col0[4];     // rgb at birth, w: spin (radians per second)
    float        Col1[4];     // rgb at death, w: mean scale of World
};

// 1 when the GPU driven emitter pipeline could be built (needs SR_ParticlesSupported too); otherwise the host keeps simulating 3D clouds itself (SR_AddParticles)
SR_API int SR_EmittersSupported(SRRenderer* r);

// Queues an emitter: Idx[1] particles (instances) starting at particle number Idx[0]. softnessExponent, wispiness, additive and opacity as in SR_AddParticles. Returns 0 on failure.
SR_API int SR_AddEmitter(SRRenderer* r, const SREmitter* emitter, float softnessExponent, float wispiness, int additive, float opacity);

// ---- Stage 09: PICTURE EMITTER. An emitter whose shape code (Idx[3]) is 8 is born from a picture: SR_SetLastEmitterPicture gives the emitter queued last the clip's picture (and optionally its depth and matte)
// and the numbers that place it (SREmitterPicture); the vertex shader picks the birth pixels (Shaders/ParticleShaders.h, kEmitterPictureVSAdd). Nothing is read back, nothing is stored between frames.
// An emitter with shape 8 that gets no picture (older host, SPARKYEDIT_FX_PICTURE_PARTICLES=off, the picture could not be bound) is drawn as a BOX (shape 3) of the size the host put in Emit[3] (width) and Emit2[0] (height):
// the host fills them with the picture's rectangle, so the fallback is a cloud over the picture, never a crash and never nothing.
struct SREmitterPicture
{
    float Origin[4];  // xyz: emitter space position of picture uv (0, 0), the top left corner; w: weight, 0 alpha, 1 luma, 2 matte, 3 edge
    float AxisU[4];   // xyz: emitter space vector for +1 in u; w: flags, 1 colour from the picture, 2 assemble (the particle arrives at its pixel), 4 depth picture bound, 8 matte picture bound, 16 the matte is the picture's alpha
    float AxisV[4];   // xyz: emitter space vector for +1 in v (down the picture); w: emitter units of Z over the depth picture's range (0 = flat)
    float Size[4];    // x, y: the colour picture's size in pixels (filled by the renderer), z: the picture's aspect (w / h), w: reserved
    float Front[4];   // x: front mode (0 none, 1 sweep, 2 organic sweep, 3 radial), y: angle in radians, z: roughness 0..0.85, w: noise scale (cells per picture height)
    float Front2[4];  // x: softness (edge width 0.01..0.5), y: seed, z: reveal start on the emitter's clock (seconds, prewarm included), w: 1 / reveal seconds
};

// 1 when the picture emitter pipeline could be built (needs SR_EmittersSupported too); otherwise the host sends shape 8 emitters as boxes (see above). 0 also under SPARKYEDIT_FX_PICTURE_PARTICLES=off.
SR_API int SR_EmitterPicturesSupported(SRRenderer* r);

// ---- Stage 10: DEPTH MESH. A picture of the 3D scene drawn as a (cols + 1) x (rows + 1) vertex grid pushed out by z (the host's depth), with the layer's own pixel shader, effects, MSAA and depth. SPARKYEDIT_FX_DEPTHMESH=off: none.
SR_API int SR_DepthGridSupported(SRRenderer* r);
SR_API int SR_SetLastDrawDepthGrid(SRRenderer* r, int cols, int rows, const float* z, int zCount, const uint32_t* idx, int idxCount);

// Gives the emitter queued last (SR_AddEmitter, Idx[3] = 8) its picture. colour*: the clip's picture the way a layer's own picture comes (a D3D12 decoder picture = shared handle + id + fence, else a texture pointer);
// depth* and matte* the same, optional (null / 0 = none; flags 4 / 8 / 16 in pic->AxisU[3] say which are meant). pic is copied. Returns 1 when the picture is bound, 0 when it is not (the emitter is then drawn as a box).
SR_API int SR_SetLastEmitterPicture(SRRenderer* r, const SREmitterPicture* pic, void* colorTex, void* colorShared, uint64_t colorSharedId, uint64_t colorFence,
                                    void* depthTex, void* depthShared, uint64_t depthSharedId, uint64_t depthFence, void* matteTex, void* matteShared, uint64_t matteSharedId, uint64_t matteFence);

// ---------------------------------------------------------------- imported models (glTF) ----------------------------------------------------------------
// A model is a list of parts (one per glTF primitive), each with its own triangles and base colour texture. The host uploads them once (SR_ModelPartCreate)
// and queues them every frame (SR_AddModelPart) with the same world matrix a built-in sphere would get: the model must be stored centred on the origin and
// scaled to fit a sphere of diameter 1. Lit and depth tested like the built-in meshes.
SR_API int  SR_ModelSupported(SRRenderer* r);
// verts = vertexCount * 8 floats (position, normal, uv), indices = indexCount 32 bit indices (triangle list), rgba = base colour texture w * h * 4 (straight alpha, row 0 top) or null,
// baseColor = 4 floats or null, cutout 1 = alpha tested at `cutoff`. Returns the part id, or -1.
SR_API int  SR_ModelPartCreate(SRRenderer* r, const float* verts, int vertexCount, const unsigned int* indices, int indexCount, const unsigned char* rgba, int texW, int texH,
                               const float* baseColor, int cutout, float cutoff);
SR_API void SR_ModelPartRelease(SRRenderer* r, int part);
// Replaces the vertices of an uploaded part (vertexCount * 8 floats, the same count as at creation): a POSED model is skinned on the CPU and uploaded again every frame. The first call must carry the part's
// triangle list (indices, indexCount) so the ray traced shadows can follow the pose; later calls may pass null. Every posed instance of a model needs parts of its own. Returns 1 on success, 0 otherwise.
SR_API int  SR_ModelPartUpdate(SRRenderer* r, int part, const float* verts, int vertexCount, const unsigned int* indices, int indexCount);
SR_API int  SR_AddModelPart(SRRenderer* r, int part, const float* world, float opacity, const float* corners24);
// Same, with the texture filtering of this draw: 0 smooth (bilinear / trilinear), 1 pixelated (nearest when magnified, mip filtered when shrunk), 2 nearest (no mips).
SR_API int  SR_AddModelPartEx(SRRenderer* r, int part, const float* world, float opacity, const float* corners24, int filter);

// Marks the draw queued last (SR_AddMesh / SR_AddMeshWarped / SR_AddModelPart(Ex)) as UNLIT: no light interaction (its colour or texture is drawn as it is: ambient, lights and
// specular are ignored) and it casts no shadow. For skyboxes and backdrops. Call it right after queueing the draw; ignored for flat layers.
SR_API void SR_SetLastDrawUnlit(SRRenderer* r, int unlit);
SR_API void SR_SetLastDrawCrop(SRRenderer* r, float left, float top, float right, float bottom);
SR_API int  SR_CreatePbrTexture(SRRenderer* r, int width, int height, const void* rgbaBytes, int srgb);
SR_API void SR_DestroyPbrTexture(SRRenderer* r, int texHandle);
SR_API void SR_SetLastDrawPbr(SRRenderer* r, float baseR, float baseG, float baseB, float metallic, float roughness, float normalStrength, float aoStrength, float emissiveR, float emissiveG, float emissiveB, float uvTiling, int albedoTex, int metallicTex, int roughnessTex, int normalTex, int aoTex, int emissiveTex, float opacity, int opacityTex);

// Blend mode of the draw queued last: a flat layer (SR_AddLayer*, SR_AddLayerText, SR_AddLayerTextureEx 3D pictures) or the SR_EndIsolate marker of a mesh / model (call SR_BeginIsolate before its draws and
// SR_EndIsolate after, then this). mode = Opacity > Blend Mode index: 0 Normal, 1 Darken, 2 Multiply, 3 Color Burn, 4 Linear Burn, 5 Lighten, 6 Screen, 7 Color Dodge, 8 Add, 9 Overlay, 10 Soft Light, 11 Hard Light,
// 12 Linear Light, 13 Vivid Light, 14 Pin Light, 15 Difference, 16 Exclusion, 17 Subtract, 18 Divide, 19 Hue, 20 Saturation, 21 Color, 22 Luminosity. The layer is drawn alone into a transparent canvas sized target (its
// opacity included) and mixed with a copy of the canvas by the mode: result = (1 - a) * canvas + a * Blend(canvas, layer). Not drawn in the scene view. A mesh isolate that also carries shader effects (Motion Blur)
// runs the effects and is drawn Normal. Particle clouds of the 3D scene are not blended.
SR_API void SR_SetLastDrawBlend(SRRenderer* r, int mode);
// Layer flags of the draw queued last (same bits as SR_AddLayerTextureEx / SR_AddLayerSharedEx):
// 1 = straight alpha, 2 = picture of the 3D scene (depth tested), 4 = soft-edged picture (depth tested, never written).
SR_API void SR_SetLastDrawFlags(SRRenderer* r, int flags);
// Track Mattes: matteRole = 1 captures this layer into the matte target (not drawn onto canvas); matteMode = 1..4 (Alpha, AlphaInv, Luma, LumaInv) masks this layer by the captured matte.
SR_API void SR_SetLastDrawTrackMatte(SRRenderer* r, int matteRole, int matteMode);
// Depth of field: the canvas depth buffer value (0..1) the finished isolated object (call after SR_EndIsolate) is stamped into the depth with, where its picture ends up after its effects. Out of range = none.
SR_API void SR_SetLastDrawDepth(SRRenderer* r, float depth);

// Shader transitions (see Pipelines/TransitionPipeline.cpp). Register the HLSL once per effect index (>= 1), then mark the layers of the transition right after queueing them.
SR_API int  SR_RegisterTransitionShader(SRRenderer* r, int effect, const char* source);
SR_API void SR_SetLastDrawTransition(SRRenderer* r, int effect, float progress, int incoming, int partner, float seed, float aspect, const float* params);
SR_API int  SR_GetTransitionError(SRRenderer* r, int effect, char* buffer, int size);
// Stage 03 pair transitions (a transition registered with the same SR_RegisterTransitionShader whose source defines Transition(PairInput t)): marks the layer queued last as the leaving (role 0) or the arriving
// (role 1) clip of pair `pairId`. Queue both back to back. See Api/Layers.cpp.
SR_API void SR_SetLastDrawPairTransition(SRRenderer* r, int effect, int role, int pairId, float progress, float seed, float time, float duration, float aspect, int hasFrom, int hasTo, const float* params16);
// Floats one picture transition (layer or pair) can take IN TOTAL (128). Keep in step with TransitionDefinition.TotalFloats (C#).
SR_API int  SR_TransitionFloatLimit();
// Extended parameters of the transition just set by SR_SetLastDrawTransition (> 4 params) or SR_SetLastDrawPairTransition (> 16 params): values[0..count-1] (at most 128 floats). Null = none.
SR_API void SR_SetLastDrawTransitionExtras(SRRenderer* r, int count, const float* values);
// Stage 11 scene transitions (3D templates):
// - SR_SetLastDrawSceneRole: draws the flat layer queued last (with its full effect chain) into the GPU role target (role 0 = From, 1 = To) instead of the canvas, and resolves it. Zero CPU readback.
// - SR_SetLastDrawLiveTex: on a model part draw queued last, binds the captured GPU role texture (0 = From, 1 = To) as g_BaseTex; specular / shininess >= 0 override the mesh material.
// - SR_BeginSceneBlock / SR_EndSceneBlock: pushes a 3D transition camera (viewProj 16 floats row-major, eye 3 floats) and optional studio lighting rig, clears depth at entry/exit, and restores the main camera/lights.
SR_API void SR_SetLastDrawSceneRole(SRRenderer* r, int role);
SR_API void SR_SetLastDrawLiveTex(SRRenderer* r, int role, float specular, float shininess);
SR_API int  SR_BeginSceneBlock(SRRenderer* r, const float* viewProj16, const float* eye3, int overrideLights, const float* ambientRgb, const SRLight* lights, int lightCount);
SR_API int  SR_EndSceneBlock(SRRenderer* r);
// Stage 05 (depth / matte for effects): gives the layer queued last the depth (and matte) picture of its source. flags: 1 = depth given, 2 = the matte is the alpha of the effects' input picture, 4 = a matte picture given.
// A picture comes as a D3D12 decoder picture (shared handle, id, fence) or as a texture pointer (a still's ITexture*, or a D3D11 texture), like a layer's own picture. Returns 1 when all that was asked is bound.
// The effects that carry `sparky:depth` / `sparky:matte` then read it with FetchDepth / FetchMatte / DepthNormal; without it HasDepth() = 0. SPARKYEDIT_FX_AUX=off binds nothing.
SR_API int SR_SetLastDrawAux(SRRenderer* r, int flags, void* depthTex, void* depthShared, uint64_t depthSharedId, uint64_t depthFence, void* matteTex, void* matteShared, uint64_t matteSharedId, uint64_t matteFence);
// Linux/Vulkan helper: uploads a CPU-decoded video frame (BGRA / NV12 / I420) into a cached BGRA8 ITexture* owned by the renderer (keyed by frameId),
// suitable for passing to SR_SetLastDrawAux, SR_SetLastDrawTemporal*, and SR_SetLastEmitterPicture. Returns nullptr on failure.
SR_API void* SR_UploadAuxPixels(SRRenderer* r, const void* pixels, int width, int height, int layout, uint64_t frameId);
// Stage 08 (temporal access for effects): gives the layer queued last the clip's SOURCE pictures at the frames of its effects' time window (`sparky:time(a, b)`): `count` (2..13) pictures, the first is the frame
// `minOffset` relative to the current one, each given like a layer's own picture (shared handle, id, fence or a texture pointer). Returns count, or 0 (nothing bound: FetchAt then returns the effect's input).
// Call after SR_SetLastDrawEffects. SPARKYEDIT_FX_TEMPORAL=off binds nothing. See Frame/Temporal.cpp.
SR_API int SR_SetLastDrawTemporal(SRRenderer* r, int count, int minOffset, void** tex, void** shared, const uint64_t* sharedIds, const uint64_t* fences);
// Same, with the persistent ring: keys[k] names the picture of slot k (clip + key); tex[k] == null = "it is in the ring already" (see SR_TemporalRingHas). Pictures that are given are kept in the ring.
SR_API int SR_SetLastDrawTemporalRing(SRRenderer* r, int clipId, int count, int minOffset, const int64_t* keys, void** tex, void** shared, const uint64_t* sharedIds, const uint64_t* fences);
// 1 when the ring holds the picture (clip, key); it is then kept for the next render. Callable from the decode thread.
SR_API int SR_TemporalRingHas(SRRenderer* r, int clipId, int64_t key);

// Shader effects of the Effects panel (see Pipelines/EffectPipeline.cpp). Register the HLSL once per effect index (>= 1), then mark the layer queued last with the chain it carries.
// effects: `count` (1..4) effect indices in chain order; params: count x 4 floats; time = seconds since the clip's first frame; aspect = picture width / height. No effect on meshes.
SR_API int  SR_RegisterEffectShader(SRRenderer* r, int effect, const char* source);

// Stage 06 (multi pass effects): the pass table of an effect whose source carries the marker `sparky:multipass` (the source then has no `Effect` function: every pass names its own entry). Call it right after
// SR_RegisterEffectShader for that effect. The layout is shared with the C# NativePassDesc (DiligentRenderer.cs): keep both in step. Returns 1 = accepted, 0 = refused (the reason is in SR_GetEffectError and names the pass).
//   Name       the pass's name (SPARKY_PASS_<NAME> in the shader)         Entry   the HLSL function, float4 Entry(EffectInput e)
//   Scale      size of the pass texture relative to the node's input size, 0.0625 .. 1 (clamped)
//   Input      -1 = the effect's input picture, else the index of an EARLIER pass (Fetch() reads it)
//   ExtraCount / Extra[3]  earlier passes bound as extra textures (FetchPass), at most 3
//   Format     0 = RGBA16F, 1 = R11G11B10F (opaque intermediates: half the memory traffic); the last pass is always RGBA16F
// At most 8 passes. An older DLL lacks this export: the C# side catches EntryPointNotFoundException and the effect then fails visibly.
struct SRPassDesc
{
    const char* Name;
    const char* Entry;
    float       Scale;
    int         Input;
    int         ExtraCount;
    int         Extra[3];
    int         Format;
};
SR_API int  SR_RegisterEffectPasses(SRRenderer* r, int effect, const SRPassDesc* passes, int count);
// Image sets of shader effects AND transitions (see Frame/EffectTextures.cpp): set 0..7 = one GPU texture array, uploaded ONCE, visible to the shader as g_FxTex0..7. pixels = `layers` images one after the other, each width x height
// texels (rows top to bottom), channels = 1 (gray, read as .r) or 4 (RGBA8; srgb != 0: the colour is sRGB). A full mip chain is built here. pixels = null or layers = 0 clears the set. Returns 1 / 0 (SR_LastError).
SR_API int  SR_SetEffectTextureSet(SRRenderer* r, int set, int width, int height, int layers, int channels, const unsigned char* pixels, int srgb);
// Stage 04: the same with a format and flags. format 0 = 8 bit (exactly SR_SetEffectTextureSet), 1 = 16 bit FLOAT per channel (channels 1 = R16F, 4 = RGBA16F; `pixels` holds IEEE halves, unclamped HDR).
// flags bit 0 = no mip chain (LUT strips). An old DLL lacks this export: the host catches EntryPointNotFoundException and uses SR_SetEffectTextureSet for 8 bit sets only.
SR_API int  SR_SetEffectTextureSetEx(SRRenderer* r, int set, int width, int height, int layers, int channels, int format, const void* pixels, int srgb, int flags);
SR_API void SR_SetLastDrawEffects(SRRenderer* r, int count, const int* effects, const float* params, float time, float aspect);
// The masks of the effects SR_SetLastDrawEffects just gave the layer (call it right after): masks = count x 16 floats (one header per effect, zeros = no mask), points = pointCount x (x, y) vertices
// of the Custom masks (picture units, y down; at most 1024). See SparkyMaskCoverage in Shaders/LayerShaders.h for the header layout.
SR_API void SR_SetLastDrawEffectMasks(SRRenderer* r, int count, const float* masks, int pointCount, const float* points);
// Floats one effect can take IN TOTAL (128: floats 0..15 above, float 15 = the master strength, floats 16..127 below). Keep in step with ShaderEffectDefinition.TotalFloats (C#).
SR_API int  SR_EffectFloatLimit();
// The EXTENDED parameters of the effects SR_SetLastDrawEffects just gave the layer (call it right after it): extras = count x 112 floats, floats 16..127 of every effect. null = none (the usual case). See g_FxPX in Shaders/LayerShaders.h.
SR_API void SR_SetLastDrawEffectExtras(SRRenderer* r, int count, const float* extras);
SR_API int  SR_GetEffectError(SRRenderer* r, int effect, char* buffer, int size);

// ---------------------------------------------------------------- GPU text layers (glyph atlas + batched quads) ----------------------------------------------------------------
// One quad of a text layer: selection highlight bar, drop-shadow glyph, outline glyph, fill glyph, or caret bar.
struct SRTextQuad
{
    float Dst[4];   // u0, v0, u1, v1 in 0..1 over the text layer (origin top left)
    float Src[4];   // u0, v0, u1, v1 in 0..1 over the glyph atlas
    float Color[4]; // straight-alpha r, g, b, a (0..1)
    int   Channel;  // low byte: 0 = solid colour (selection / caret), 1 = atlas R (fill), 2 = atlas G (outline), 3 = atlas B (CPU baked shadow), 4 = the layer's GPU shadow picture (SR_SetLastTextShadow); bits 8..15: draw pass inside the layer (0 selection, 1 shadow, 2 outline, 3 fill, 4 caret)
};

// Returns the side length in pixels of the renderer's square GPU glyph atlas texture (e.g. 4096), or 0 when GPU text is not available.
SR_API int SR_TextAtlasSize(SRRenderer* r);

// Uploads one glyph's coverage rectangle (BGRA8: R = fill, G = outline, B = shadow, A = 255) into the renderer's GPU glyph atlas at (x, y).
SR_API int SR_TextAtlasUpload(SRRenderer* r, int x, int y, int width, int height, const void* bgra, int stride);

// Queues a GPU text layer for the current frame.
//   flags: bit 0 (1) = depth-tested 3D layer, bit 1 (2) = quads overlap (outline / shadow present).
// Followed optionally by SR_SetLastDrawTransition / SR_SetLastDrawEffects just like any flat layer.
SR_API int SR_AddLayerText(SRRenderer* r, int slot, int width, int height, const SRTextQuad* quads, int count, const float* model, float opacity, int flags);

// GPU drop shadow of a text layer. SR_TextShadowSupported = 1 when the renderer has the passes for it (otherwise the host bakes shadows into the glyph atlas as before).
// SR_SetLastTextShadow gives the layer queued last by SR_AddLayerText its shadow: `maskQuads` (Channel 1 / 2 glyph quads with the shadow offset already in Dst, Color[3] = letter alpha) form the shape,
// grown by `spread` and blurred with Gaussian `blur` (both in layer pixels = the width / height of SR_AddLayerText), drawn `scale` picture pixels per layer pixel.
// The layer shows the result with one quad of Channel 4 in its own quad list (Dst = the whole layer 0..1, Src ignored, Color = shadow colour and alpha, bits 8..15 = pass 1).
SR_API int SR_TextShadowSupported(SRRenderer* r);
SR_API int SR_SetLastTextShadow(SRRenderer* r, const SRTextQuad* maskQuads, int count, float blur, float spread, float scale);
