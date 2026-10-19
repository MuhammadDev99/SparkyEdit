// SceneRenderer: a thin flat-C layer over Diligent Engine, called from C# through P/Invoke.
// Matrices are 16 floats in System.Numerics order (row-major, row-vector convention: worldPos = v * M).
#pragma once
#include <stdint.h>

#if defined(_WIN32)
#    define SR_API extern "C" __declspec(dllexport)
#else
#    define SR_API extern "C"
#endif

struct SRRenderer;

enum SRBackend { SR_D3D11 = 0, SR_D3D12 = 1 };
enum SRLayout  { SR_BGRA = 0, SR_NV12 = 1, SR_I420 = 2 }; // same numbers as PictureLayout on the C# side

// Creates the device, context and swap chain for the window. Returns null on failure: SR_LastError() says why.
SR_API SRRenderer* SR_Create(void* hwnd, uint32_t width, uint32_t height, int backend);
// Same, for D3D11 only, but attaches to an existing ID3D11Device* (the VideoDecoder.dll's, see GpuVideoDecoder.D3D11Device) instead of creating
// one, so decoded textures can be drawn with no copy (SR_AddLayerTexture). The device must have been created with VIDEO_SUPPORT and
// BGRA_SUPPORT (the decoder does that). Multithread protection is switched on for it. The caller keeps the device alive for the renderer's life.
SR_API SRRenderer* SR_CreateShared(void* hwnd, uint32_t width, uint32_t height, void* d3d11Device);
SR_API void        SR_Destroy(SRRenderer* r);
SR_API const char* SR_LastError();

SR_API void SR_Resize(SRRenderer* r, uint32_t width, uint32_t height);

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

// Draws the last frame again (after a resize): only scales the existing canvas texture into the window, the layers are not drawn again.
SR_API void SR_Redraw(SRRenderer* r);
// Black; frees the layer textures.
SR_API void SR_Clear(SRRenderer* r);

// Viewer overlay (on-screen controls): solid coloured quads drawn in WINDOW PIXELS on top of the letterboxed canvas, every time the window is
// presented (SR_EndFrame, SR_Redraw, SR_Clear), so the controls survive a resize and playback with no extra call. Not part of the canvas
// texture: an overlay never reaches an export. `quads` = count * 12 floats: x0 y0 x1 y1 x2 y2 x3 y3 (corners in order, window pixels,
// origin top left) then r g b a (straight alpha, 0..1). count 0 (or null) removes the overlay. The data is copied.
SR_API void SR_SetOverlay(SRRenderer* r, const float* quads, int count);

// ---------------------------------------------------------------- 3D (meshes, camera, lights) ----------------------------------------------------------------
// Flat layers (above) are painter's-order quads. Meshes are real geometry: lit, and depth-tested against each other. Draws keep the order they were
// added in; a flat layer drawn after a mesh covers it, a mesh drawn after a flat layer covers it. Everything is optional: SR_MeshSupported says whether
// the mesh pipeline could be built (otherwise the host keeps drawing its own picture of the object as a flat layer).
enum SRMesh { SR_MESH_CUBE = 0, SR_MESH_SPHERE = 1 };

// One light. Vectors are in WORLD space (X right, Y up, Z toward the viewer).
//   VecType[0..2]: type 0 (directional) = the direction TOWARD the light; type 1 (point) = its position.   VecType[3]: the type (0 or 1).
//   ColorIntensity[0..2]: colour, [3]: intensity (the colour is multiplied by it).   RangePad[0]: range of a point light, world units (0 = none).   RangePad[1]: 1 = this light may cast the shadow (0 = never; the first directional light that may, else the first point light that may).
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

// Scene lighting for the meshes: ambientRgb = 3 floats (or null: unchanged), lights = `count` SRLights (count 0 = unlit apart from ambient). Replaces the previous lights.
SR_API void SR_SetLights(SRRenderer* r, const float* ambientRgb, const SRLight* lights, int count);

// Shadows. 1 when the shadow map and its depth only pipeline could be built.
SR_API int  SR_ShadowsSupported(SRRenderer* r);
// Switches shadows on / off. strength 0..1 = how much of the light a shadowed point loses (1 = the shadow is as dark as the ambient light leaves it). Keeps its value until changed.
// One light casts shadows: the first Sun (directional), else the first Light (point; a cube map out to the light's Range, every object inside that range casts, wherever the other objects are).
// Every mesh / imported model part that is not see-through (opacity >= 0.5, not an alpha blended material) casts and receives; flat pictures do neither.
SR_API void SR_SetShadows(SRRenderer* r, int enabled, float strength);
// Fidelity of the lighting, the same for every light and object. Keeps its values until changed; call between frames.
//   shadowResolution: the shadow QUALITY LEVEL, as texels across the scene (512..16384; 0 = leave as is). The sun's map is exactly resolution x resolution. A point light gets the same
//                     sharpness: its cube faces are sized so a texel has the sun's world size at the middle of the scene, so its map (3 faces wide, at most 16384) is larger than the
//                     sun's. Video memory is side^2 * 4 bytes (8192 = 256 MB, 16384 = 1 GB): the sun at the level, a point light about 2x to 9x that, up to 1 GB.
//   shadowSoftness:   0..1, the width of the shadow edge (0 = as sharp as the map allows).
//   shadowBias:       0.1..4, multiplies the depth bias and the normal offset (1 = default).
//   specular:         0..3, multiplies every specular highlight (0 = matte, 1 = default).
SR_API void SR_SetFidelity(SRRenderer* r, int shadowResolution, float shadowSoftness, float shadowBias, float specular);
// Legacy (kept so older hosts still link): the map no longer follows the screen, the quality level of SR_SetFidelity alone decides its size. The map is kept between frames
// while the light and the casters do not change (orbiting the camera, paused frames).
SR_API void SR_SetShadowOptions(SRRenderer* r, int adaptiveResolution, float texelsPerPixel);

// Culling distance of the Scene Viewer's free camera (world units, 0 = off; keeps its value until changed). Meshes, model parts and shadow casters that lie completely
// farther than this from the camera are not drawn, and not drawn into the shadow map (which is then fitted to what remains: sharper shadows). The host also uses it as
// the camera's far clip plane. No effect on the camera viewer / the final render.
SR_API void SR_SetCullDistance(SRRenderer* r, float distance);
// Shadow edge smoothing 0..1 (default 0.5, 0 = off): the shadow filter is widened and the edge tightened back, so edges follow a smooth contour instead of a texel staircase.
SR_API void SR_SetShadowSmoothing(SRRenderer* r, float smoothing);
// Sun shadow range and detail-over-distance curve (see ShadowSystem.h). maxDistance: world units from the camera (0.5..100000); shadows fade out over its last 15% and are gone beyond it.
// quality: `count` (>= 2) samples of the wanted detail 0..1 (1 = sharpest) over sqrt(distance / maxDistance), 0 = at the camera .. 1 = at the max distance. null / count < 2 keeps
// the current curve. Only the curve's shape matters: the shadow map is always fully spent, following it. Keeps its values until changed; call between frames.
SR_API void SR_SetShadowDistance(SRRenderer* r, float maxDistance, const float* quality, int count);
// Absolute limits of that graph, in shadow texels per world unit: maxResolution = its top and a CAP on sharpness (never sharper, however big the map is; the spare texels reach farther),
// minResolution = its bottom (the coarsest far detail wanted). If the shadow map is too small for the graph everything gets coarser by the same factor. maxResolution 0 = relative mode
// (only the graph's shape counts, the whole map is spent). Keeps its values until changed; call between frames.
SR_API void SR_SetShadowResolution(SRRenderer* r, float minResolution, float maxResolution);

// Queues a mesh. world = 16 floats, the object's world matrix (unit cube: edge 1, unit sphere: diameter 1, both centred). NO perspective in it: the camera is applied here.
SR_API int SR_AddMesh(SRRenderer* r, int mesh, const float* world, float opacity);

// Same as SR_AddMesh, with a corner pin: corners = 24 floats, the 8 corners of the mesh's box (x, y, z) where they end up in the mesh's own space (box = -0.5..0.5).
// Order: front face (z = +0.5) top left, top right, bottom right, bottom left, then the back face (z = -0.5) in the same order.
SR_API int SR_AddMeshWarped(SRRenderer* r, int mesh, const float* world, float opacity, const float* corners);

// Same as SR_AddLayerTexture with flags: 1 = the picture's own straight alpha shapes the layer, 2 = the picture lives in the 3D scene: it is depth tested
// against the meshes (and the other 3D pictures) instead of being painted over them in order.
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
//   ShadowMs: the shadow pass (0 when the map was kept).  CanvasMs: the whole scene pass INCLUDING ShadowMs.  OverlayMs: HUD / geometry / overlay drawn over the scene.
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
    //   GpuShadowMs: the shadow pass on the GPU (0 when the map was kept).  GpuSceneMs: the scene pass (meshes, models, flat layers, resolve), which holds every pixel's
    //   shadow lookups.  GpuBlitMs: HUD / overlay / blit into the window.  GpuTotalMs: the three added up (the GPU time of the frame, without idle gaps).
    double GpuShadowMs;
    double GpuSceneMs;
    double GpuBlitMs;
    double GpuTotalMs;
    int    GpuState;
    // ---- what the shadow system did in the last frame (ShadowFrameInfo) ----
    int    ShadowActive;      // 1: a shadow map exists this frame
    int    ShadowMode;        // 0 kept (nothing redrawn), 1 partial (only changed rectangles), 2 full
    int    ShadowLight;       // 0 none, 1 sun, 2 point light
    int    ShadowViews;       // views drawn into the map (1 sun, 6 point light)
    int    ShadowCasters;     // eligible casters in the scene
    int    ShadowDrawCalls;   // caster draws submitted this frame
    int    ShadowMapSize;     // side of the whole map in texels
    int    ShadowFaceSize;    // point light: side of one cube face
    int    ShadowFilterMode;  // receiver filter in use: 0 = legacy per texel loop, 1 = fast path (same result, fewer ALU ops and early outs)
    float  ShadowFilterW;     // filter width in texels (the exact filter reads (ceil(W) + 1)^2 texels per lit pixel)
    float  ShadowDirty;       // partial redraw: fraction of the views' area that was redrawn
    int    ShadowLookup;      // 1: the receivers look the shadow up, 0: SPARKYEDIT_SHADOW_LOOKUP=0 switched the lookup off (a measuring switch)
    int    Reserved;          // pads the struct to 144 bytes (the C# FrameStats must have the same size)
};
SR_API void SR_GetFrameStats(SRRenderer* r, SRFrameStats* out);

// Extra geometry of the scene view, drawn after the queued draws, already projected by the host: `count` vertices of 8 floats = clip x y z w, then r g b a
// (straight alpha), as a triangle list. pass 0: depth tested against the scene (grid, camera frame); pass 1: always on top (gizmos, selection boxes, pin cage).
// The data is copied. count 0 (or null) clears the pass.
SR_API void SR_SetViewGeometry(SRRenderer* r, int pass, const float* verts, int count);

// A picture drawn over everything in WINDOW PIXELS (the toolbar and the info cards of the scene view: the host rasterizes the text itself).
// id 0..7. bgra = w * h * 4 bytes, B G R A with STRAIGHT alpha, origin top left (null: only move the picture that is already there). w 0 removes the picture.
SR_API void SR_SetHudImage(SRRenderer* r, int id, const unsigned char* bgra, int w, int h, int x, int y);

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
SR_API int  SR_AddModelPart(SRRenderer* r, int part, const float* world, float opacity, const float* corners24);
// Same, with the texture filtering of this draw: 0 smooth (bilinear / trilinear), 1 pixelated (nearest when magnified, mip filtered when shrunk), 2 nearest (no mips).
SR_API int  SR_AddModelPartEx(SRRenderer* r, int part, const float* world, float opacity, const float* corners24, int filter);

