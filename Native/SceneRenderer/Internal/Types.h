// Types.h: the plain data structs the renderer passes around: shader constant blocks, draw commands, slots, mesh data. No logic besides DrawBeyondDistance.
#pragma once
#include "Internal/Common.h"

#include <bitset>
#include <cstdint>
#include <memory>
#include <vector>

struct HudConsts
{
    float Rect[4];
    float Screen[4];
};

struct ViewVertex
{
    float P[4]; // clip space x y z w
    float C[4]; // straight alpha colour
};

struct TextConsts
{
    float Mvp[16];
    float Params[4]; // x: layer opacity
    float Plane[4];  // depth tested text: z = x * px + y * py + z in canvas pixels (the layer's plane, same for every pass); w = 1 when valid, 0 = interpolated depth
};

// Constants of the full screen passes of the GPU text shadow (TsConstants in Shaders/TextShadowShaders.h)
struct TsConsts
{
    float A[4]; // xy: size of the region the pass writes, zw: size of the region it reads
    float B[4]; // x: jump flood step, y: sigma, zw: blur direction
    float C[4]; // x: spread in pixels
};

struct TextVertex
{
    float Pos[2];   // 0..1 over the text layer
    float UV[2];    // 0..1 over the glyph atlas
    float Color[4]; // straight alpha r, g, b, a
    float Mode[4];  // x: 0 = solid, 1 = atlas.r (fill), 2 = atlas.g (outline), 3 = atlas.b (shadow)
};

// One particle of a GPU particle cloud (SR_AddParticles, struct SRParticle in SceneRenderer.h): the per instance vertex of the particle pass. 16 floats = 64 bytes; keep in step with the C#
// ParticleCloud and the input layout in Pipelines/ParticlePipeline.cpp.
using ParticleInstance = SRParticle;
static_assert(sizeof(SRParticle) == 64, "SRParticle is 16 floats: the C# side and the vertex layout rely on it");

static_assert(sizeof(SREmitterPicture) == 96, "SREmitterPicture is six four-value groups: the C# side and the shader's PictureConstants rely on it");
static_assert(sizeof(SREmitter) == 240, "SREmitter is a matrix, the index group and 10 four-value groups: the C# side and the shader's EmitterConstants rely on it");

// Constants of the particle pass (ParticleConstants in Shaders/ParticleShaders.h)
struct ParticleConsts
{
    float Camera[16];  // world -> clip (the same matrix the meshes use)
    float Right[4];    // xyz: the world direction of the screen's +x (unit), taken from Camera
    float Up[4];       // xyz: the world direction of the screen's +y (unit)
    float Params[4];   // x: falloff exponent, y: wispiness 0..1, z: layer opacity, w: 1 = additive
    float Params2[4];  // reserved
};

struct HudImage
{
    RefCntAutoPtr<ITexture>               Tex;
    RefCntAutoPtr<IShaderResourceBinding> Srb;
    int                                   W = 0, H = 0, X = 0, Y = 0;
    bool                                  Visible = false;
};

struct OverlayConsts
{
    float P01[4];
    float P23[4];
    float Color[4];
    float Screen[4];
};

struct OverlayQuad
{
    float P[8];
    float Color[4];
};

// Floats one shader effect of the Effects panel can take: four float4 (EffectInput.values .. .values4). Keep in step with ShaderEffectDefinition.MaxFloats (C#).
constexpr int kFxFloats = 16;

// EXTENDED parameters: an effect that needs more than the 15 parameters of its four float4 (+ the strength) carries floats 16 .. kFxTotalFloats - 1 in a second, STRUCTURED buffer (g_FxPX in
// Shaders/LayerShaders.h), not in the constant buffer: kMaxFx effects x kFxTotalFloats floats would fill the whole 64 KB of a constant buffer on their own. Floats 0..15 stay exactly where they were
// (g_FxP), so every effect that fits in 16 floats is untouched. The buffer holds kFxExtVec4 float4 per chained effect SLOT (the effect's position in the pass that draws it).
// Keep in step with ShaderEffectDefinition.ExtFloats (C#) and with kFxExtVec4 in Shaders/LayerShaders.h (HLSL cannot read this constant: EffectPipeline.cpp checks the two agree).
constexpr int kFxTotalFloats = 128;
constexpr int kFxExtFloats   = kFxTotalFloats - kFxFloats; // 112
constexpr int kFxExtVec4     = kFxExtFloats / 4;           // 28
static_assert(kFxExtFloats % 4 == 0, "the extended parameters are packed as float4");

// Effects of the Effects panel one layer can carry. Keep in step with ShaderEffectDefinition.MaxChain (C#), and with the g_FxP[kMaxFx * 4] arrays of the cbuffers in Shaders/LayerShaders.h
// (HLSL cannot read this constant: they are written out, EffectPipeline.cpp checks the two agree).
constexpr int kMaxFx = 128;

// One bit per effect of a chain (which of the requested effects made it into a pipeline)
using FxMask = std::bitset<kMaxFx>;

// The MASK of a shader effect (Effects panel): where in the picture the effect shows. Every effect of a chain has kMaskFloats floats (four float4: g_FxM[4 * effect] .. g_FxM[4 * effect + 3],
// read as EffectInput.mask0 .. mask3, see SparkyMaskCoverage in kPSEffectDecl) and the chain shares ONE pool of polygon vertices (the Custom masks), two per float4 of g_FxPts.
// Keep in step with EffectMask (C#): HeaderFloats = kMaskFloats, PoolPoints = kMaskPoolPoints.
constexpr int kMaskFloats     = 16;
constexpr int kMaskPoolPoints = 1024;

// What SR_SetLastDrawEffectMasks hands over for one layer. Shared (the draw queue copies DrawCmd around); allocated only for layers that really have a mask.
struct FxMaskData
{
    float M[kMaxFx][kMaskFloats];
    float Pts[kMaskPoolPoints][2];
    int   PointCount;
};

// What SR_SetLastDrawEffectExtras hands over for one layer: floats kFxFloats .. kFxTotalFloats - 1 of every effect of the chain (index = the effect's place in the CHAIN; the renderer copies them into slot order
// when it draws a pass). Shared like FxMaskData (the draw queue copies DrawCmd around) and allocated only for a layer whose chain really has an effect with more than kFxFloats floats.
struct FxExtData
{
    float V[kMaxFx][kFxExtFloats];
};

// What SR_SetLastDrawTransitionExtras hands over for one transition draw: all kFxTotalFloats (128) parameters of a layer (> 4 params) or pair (> 16 params) transition.
// Null for transitions that fit the base constant-buffer slots (<= 4 layer / <= 16 pair), so nothing extra is stored or uploaded.
struct TransExtData
{
    float V[kFxTotalFloats];
};

struct Consts
{
    float Mvp[16];
    float Mode[4];
    // Transition shader (see kPSTransition*): all zero for an ordinary layer. Declared in the same order in kVS / kPS / kPSTransition*.
    float Trans[4];   // x: progress 0..1, y: 1 = the incoming clip, z: 1 = the other clip of the cut takes part too, w: seed (0..1, one per transition)
    float TParams[4]; // the transition's own parameters (declared by its .sptrans file)
    float TIn[4];     // x: aspect ratio of the picture (width / height)
    // Shader effects (see kPSEffect*): the parameters of the chained effects, zero for a layer without any
    float FxP[kMaxFx][kFxFloats];  // kMaxFx effects x kFxFloats parameters (g_FxP[4 * effect] .. g_FxP[4 * effect + 3])
    float FxIn[4];    // x: time in seconds (since the clip's first frame), y: aspect ratio
    float FxM[kMaxFx][kMaskFloats];       // g_FxM[4 * effect] .. g_FxM[4 * effect + 3]: the effects' masks
    float FxPts[kMaskPoolPoints / 2][4];  // g_FxPts[i] = vertices 2 i and 2 i + 1 (x, y, x, y)
};

constexpr int kMaxLights = 8;
constexpr int kSunCascadeCount = 3;

struct MeshConsts
{
    float World[16];
    float Normal[16];
    float Camera[16];
    float Color[4];
    float Params[4];
    float Eye[4];
    float WarpOn[4];
    float Warp[8][4];
    float Flags[4];   // x: 1 = unlit, y: 1 = depth pre pass, z: 1 = the sun's visibility comes from the shadow mask (see g_Flags in the shader)
    float Crop[4];    // the part of the box cut away in 3D: x left, y top, z right, w bottom, as fractions 0..1 of the box's width / height (mesh space, +Y up); 0 = nothing cut (see g_Crop in the shader)
    float Pbr[4];     // x: 1 = PBR active, y: metallic, z: roughness, w: normalStrength
    float PbrColor[4];    // rgb: linear base color, w: uvTiling
    float PbrEmissive[4]; // rgb: linear emissive color * strength, w: aoStrength
    float PbrMaps[4];     // x: hasAlbedo, y: hasMetallic, z: hasRoughness, w: bitmask (1=normal, 2=ao, 4=emissive, 8=opacity)
    float PbrExtra[4];    // x: opacity (0..1)
};

struct LightConsts
{
    float Ambient[4];
    float Count[4];
    float Vec[kMaxLights][4];
    float Color[kMaxLights][4];
    float Fidelity[4];
    float RtInfo[4];  // ray traced sun: x light index (-1 none), y tan of the sun's half angle (softness), z bias scale, w strength
    float RtInfo2[4]; // ray traced sun variants: x rays, y adaptive, z cut out test (see g_RtInfo2)
    float RtBulbA[4]; // ray traced bulbs: 1 = light 0..3 is traced (g_RtBulbA)
    float RtBulbB[4]; // lights 4..7
    float RtBulbInfo[4]; // x: bulb ball radius as a fraction of the Range, w: strength
    float SmInfo[4];     // normal sun shadow map: x light index (-1 none), y strength (0..1), z bias scale, w softness (0..1)
    float SmSplits[4];   // xyz: max distance from eye for cascades 0, 1, 2; w: 1.0f / resolution
    float SmTexelWorld[4]; // xyz: world-space texel size for cascades 0, 1, 2; w: 0
    float SmLightVP[kSunCascadeCount][16]; // world -> light clip space (row-major) for cascades 0..2
};

// The shadow mask compute shaders' constants (MaskConstants in kMaskCommonCS)
struct MaskConsts
{
    float InvVP[16];
    float Sun[4];
    float Eye[4];
    float Trace[4];
    int   Dim[4];
    int   Misc[4];
    float Bulb[7][4];  // the traced bulbs (light order): xyz position, w Range
    float BulbInfo[4]; // x: ball radius as a fraction of the Range, y: rays per pixel, z: 1 = skip cut outs, w: number of traced bulbs
    float PrevVP[16];  // the previous frame's canvas matrix (temporal reprojection)
    float Temporal[4]; // x: history usable, y: camera moved, z: frame counter, w: ray cap per pixel
    float Temporal2[4]; // x: the scene / lights / settings changed since the previous frame
    uint32_t Denoise[4]; // x: stamp of this mask pass (the trace pass writes it into the tile flags it touches), y: 1 = the denoiser may update only every 2nd tile group (still scene), z: 1 = the denoiser counts the rays really accumulated
    float Dirty[64][4]; // the dirty boxes (Temporal2.z of them): [2 i] = min xyz, [2 i + 1] = max xyz (world space): what moved since the previous frame (see g_DirtyBox in kMaskCommonCS)
};
constexpr int kMaskDirtyBoxes = 32; // = SparkyRt::kMaxDirtyBoxes

// One shadow caster as the ray traced shadows see it: an opaque mesh / model part of this frame (the scene decides who may cast).
struct RtCaster
{
    int   Mesh   = -1;      // mesh id (0 cube, 1 sphere, 2 + n model part n)
    Mat4  Model{};          // world matrix
    bool  Warped = false;   // corner pinned: Warp holds where the 8 box corners end up (mesh space)
    float Warp[8][3] = {};
    int   Filter = 0;       // model parts: the draw's texture filtering (0 smooth, 1 pixelated, 2 nearest); a cut out part's holes follow it (RtCutoutPack.h)
};

// The shadow settings the host hands over (SR_SetShadows / SR_SetFidelity). They only drive the ray traced shadows.
struct RtSettings
{
    bool  Enabled   = false; // the host's master switch for shadows
    float Strength  = 0.85f; // 0..1 how dark a shadow is
    float Softness  = 0.35f; // 0..1 width of the penumbra (the cone of rays)
    float BiasScale = 1.f;   // multiplies the ray's start offset
};

struct MeshVertex
{
    float P[3];
    float N[3];
    float UV[2];
};

// One built-in mesh: immutable GPU buffers + its material
// An imported model part whose ray tracing geometry (BLAS) is NOT built yet. Building it costs ~3 ms per part (2 buffers + CreateBLAS + BuildBLAS) and is useless while
// ray traced shadows are off, so SR_ModelPartCreate keeps this copy instead and RtBuildPendingGeometry builds it the first frame that traces.
struct RtPendingGeo
{
    std::vector<float>         Verts;  // vertexCount * 8 floats, as uploaded
    std::vector<uint32_t>      Idx;
    std::vector<unsigned char> Rgba;   // the base colour texture, only kept for a cut out part (its alpha is registered for the ray query); empty otherwise
    int                        TexW = 0, TexH = 0;
};

struct MeshData
{
    RefCntAutoPtr<IBuffer> VB, IB;
    RefCntAutoPtr<IBuffer> PosVB; // positions only (float3), for the depth pre pass of opaque parts; null = the pre pass reads VB
    Uint32 IndexCount = 0;
    float  Albedo[3]  = {0.80f, 0.82f, 0.86f};
    float  Specular   = 0.06f;
    float  Shininess  = 48.f;
    float  Checker    = 0.f;
    float  Edge       = 0.f;
    // Local space bounding box of the vertices (frustum culling in the colour pass / depth pre pass). HasBounds false = unknown, never culled.
    float  BoundMin[3] = {0.f, 0.f, 0.f};
    float  BoundMax[3] = {0.f, 0.f, 0.f};
    bool   HasBounds   = false;

    // imported model parts only (SR_ModelPartCreate)
    bool                                  Used = false;
    RefCntAutoPtr<ITexture>               Tex;
    ITextureView*                         BaseTexSrv = nullptr; // static SRV for g_BaseTex (Tex or WhiteTex); dynamic binding swaps in PairRT[role] for Stage 11 live-textured meshes
    IShaderResourceVariable*              BaseTexVar = nullptr; // cached pixel shader g_BaseTex variable on Srb (avoids per-draw string lookup)
    RefCntAutoPtr<IShaderResourceBinding> Srb;
    RefCntAutoPtr<IShaderResourceBinding> DepthSrb;  // binding for the depth only prepass pipeline (ModelDepthPso / ModelDepthCutoutPso); null = the prepass uses Srb
    float                                 BaseAlpha = 1.f;
    bool                                  Cutout    = false;
    bool                                  Blend     = false;   // alpha blended (glTF BLEND: water, glass), drawn after the opaque parts
    float                                 Cutoff    = 0.5f;
    std::shared_ptr<RtPendingGeo>         RtPending;   // set while the ray tracing geometry of this part is still to be built (see RtPendingGeo)

    // Posed (skinned) parts only (SR_ModelPartUpdate): the host re-skins the vertices on the CPU every frame and uploads them again. The first update swaps the immutable vertex buffers
    // for default usage ones (Dynamic = true); DynIdx keeps the triangle list so the ray tracing geometry can be rebuilt from the new vertices.
    bool                                  Dynamic = false;
    std::shared_ptr<std::vector<uint32_t>> DynIdx;
};

// An external texture wrapped for Diligent, with its own SRB so a frame costs no rebinding. D3D11: a decoder ID3D11Texture2D* (same device).
// D3D12: a decoder picture imported through its NT shared handle (key = the decoder's picture id, bit 63 set), or a Diligent ITexture* made by
// SR_TextureCreate (still images; key = the pointer).
struct ExtTex
{
    uint64_t                               Key = 0;       // identity only; the wrapper below holds its own reference
    RefCntAutoPtr<ITexture>                Tex;
    RefCntAutoPtr<IShaderResourceBinding>  Srb;
    uint64_t                               LastFrame = 0;
    uint64_t                               Gen = 0;       // Stage 9: unique for every wrapper ever made (SRRenderer::SrcCounter): part of the identity of the picture the static result cache keys on
};

struct Slot
{
    std::vector<ExtTex>                    Ext;   // zero-copy textures seen on this slot (the decoder rotates a few per clip)
    RefCntAutoPtr<ITexture>                TexA, TexB, TexC;
    RefCntAutoPtr<IBuffer>                 Cb;
    RefCntAutoPtr<IShaderResourceBinding>  Srb;
    int                                    Width = 0, Height = 0, Layout = -1;
    bool                                   Hd = true;
    uint64_t                               SrcVer = 0; // Stage 9: identity of the picture the slot's own textures hold: a new number for every SR_AddLayer (pixels uploaded), kept by SR_AddLayerReuse (nothing uploaded)

    // Offscreen render target for GPU text layers when shader transitions, shader effects, or <100% opacity with overlapping passes require a composited texture
    RefCntAutoPtr<ITexture>                TextRT;
    RefCntAutoPtr<IShaderResourceBinding>  TextSrb;
    int                                    TextRtW = 0, TextRtH = 0;

    // GPU drop shadow of a text layer (see Frame/TextShadow.cpp): the finished, blurred shadow coverage (R16F, exactly ShadowW x ShadowH pixels), kept between frames
    // while the layer's shadow key does not change.
    RefCntAutoPtr<ITexture>                ShadowTex;
    int                                    ShadowW = 0, ShadowH = 0;
    uint64_t                               ShadowKey = 0;   // what ShadowTex holds (0 = nothing)
};

// Stage 10: the numbers of one depth displaced grid (SR_SetLastDrawDepthGrid), copied at queue time.
struct SRDepthGrid
{
    int                   Cols = 0;   // cells across (Cols + 1 vertices per row)
    int                   Rows = 0;   // cells down
    std::vector<float>    Z;          // (Cols + 1) * (Rows + 1) z values in the layer's own space, row by row, top row first
    std::vector<uint32_t> Idx;        // empty = every cell is two triangles; else the triangle list that stays (cut triangles left out)
};

// Stage 11: optional studio lighting rig for a 3D scene transition block (SR_BeginSceneBlock).
struct SceneBlockLights
{
    float                Ambient[3] = {0.26f, 0.27f, 0.30f};
    std::vector<SRLight> Lights;
};

struct DrawCmd
{
    int   Slot = -1;
    int   Mesh = -1;   // >= 0: a mesh (index into SRRenderer::Meshes); Model is then the plain WORLD matrix (no perspective fold) and Slot is unused
    IShaderResourceBinding* Srb = nullptr; // set for zero-copy layers (a slot's ExtTex SRB); null = use the slot's own SRB
    uint64_t  SrcId = 0;           // Stage 9: identity of the PICTURE this draw reads (0 = unknown: the static result cache never keeps what is made from it). Equal ids = equal pixels. Text layers have none here: the executor hashes their vertices
    uint64_t  Fence = 0;           // D3D12 decoder picture: the producer fence value its pixels are ready at (0 = nothing to wait for)
    ITexture* Cross = nullptr;     // D3D12 decoder picture: the imported texture, put back in COMMON after the frame so the D3D11 decoder may write it again
    Mat4  Model;
    float Opacity;
    float Alpha = 0.f; // 1 = use the picture's own straight alpha (built-in 3D objects)
    bool  Depth = false;   // a picture of the 3D scene: drawn with the mesh camera and depth tested against the meshes
    bool  SoftDepth = false; // a picture with soft, partly transparent edges (a particle emitter's picture): depth tested like Depth, but it never WRITES depth. Its faint edge pixels would otherwise
                             // claim the depth of the whole quad and hide everything drawn behind them afterwards (a dark halo where the soft edge meets another particle layer)
    bool  Warped = false;  // a mesh with a corner pin: Warp holds where its 8 box corners go (mesh space)
    float Warp[8][3] = {};
    int   Filter = 0;      // model parts only: texture filtering, 0 smooth / 1 pixelated / 2 nearest (see SampleBase in the model shader)
    bool  Cropped = false; // a mesh / model part cut in 3D (Crop on a 3D object): Crop holds what is cut away, set with SR_SetLastDrawCrop
    float Crop[4] = {};    // left, top, right, bottom: fractions 0..1 of the box's width / height (mesh space, +Y up)
    bool  Unlit = false;   // meshes / model parts: no light interaction (the colour is output as is) and no shadow casting; set with SR_SetLastDrawUnlit

    // Stage 05 (SR_SetLastDrawAux): the depth / matte pictures of this draw's SOURCE for the effects that carry `sparky:depth` / `sparky:matte`. AuxFlags: 1 = AuxDepth holds the source's depth picture,
    // 2 = the matte is the alpha of the effect's input picture, 4 = AuxMatte holds a matte picture. 0 = nothing (every draw that never asked). The textures are borrowed from the renderer's AuxExt cache;
    // AuxFence / AuxCross* work like Fence / Cross for a D3D12 decoder picture. AuxSrcId identifies the aux pictures for the static result cache (0 = unknown: nothing is kept).
    int       AuxFlags = 0;
    ITexture* AuxDepth = nullptr;
    ITexture* AuxMatte = nullptr;
    uint64_t  AuxFence = 0;
    ITexture* AuxCrossDepth = nullptr;
    ITexture* AuxCrossMatte = nullptr;
    uint64_t  AuxSrcId = 0;

    // Stage 08 (SR_SetLastDrawTemporal): the clip's SOURCE pictures at the frames TmpMin .. TmpMin + TmpCount - 1 (relative to the current one) for the effects that carry `sparky:time(a, b)`. Borrowed from the
    // AuxExt cache like the aux pictures; TmpCross / TmpFence work like Cross / Fence for D3D12 decoder pictures. PrepareTemporal (Frame/Temporal.cpp) copies them with GPU copies into one texture array
    // (TmpArr, slice k = offset TmpMin + k) at the start of the canvas pass; it clears TmpCount when that is not possible, so every pass sees "no frames". TmpNote = the report line.
    static constexpr int kMaxTmp = 13;
    int         TmpCount = 0;
    int         TmpMin   = 0;
    ITexture*   TmpTex[kMaxTmp]   = {};
    ITexture*   TmpCross[kMaxTmp] = {};
    uint64_t    TmpFence = 0;
    ITexture*   TmpArr   = nullptr;
    // Persistent ring (SR_SetLastDrawTemporalRing): TmpTex[k] == null means "frame TmpKey[k] of clip TmpClip is already in SRRenderer::TmpRing" (decoded by an earlier frame), so the host decodes only the NEW pictures.
    bool        TmpRing = false;
    int         TmpClip = 0;
    int64_t     TmpKey[kMaxTmp] = {};
    std::string TmpNote;

    // GPU particle cloud (SR_AddParticles): Count instances starting at First of SRRenderer::FrameParticles. Drawn as camera facing, depth tested, alpha blended (or additive) billboards after
    // everything opaque of the 3D scene (see RenderCanvas.cpp). Slot / Mesh are unused (-1).
    bool   IsParticles   = false;
    Uint32 PartFirst     = 0;
    Uint32 PartCount     = 0;
    float  PartExponent  = 1.f;   // falloff exponent of the puff (softness)
    float  PartWisp      = 0.f;   // 0 = smooth discs, 1 = cloudy detail
    bool   PartAdditive  = false; // light adds up where particles overlap
    int    EmitIndex     = -1;    // >= 0: a GPU driven emitter (SR_AddEmitter): index into SRRenderer::FrameEmitters, PartCount = its instances, PartFirst is unused

    // Stage 10 (SR_SetLastDrawDepthGrid): this picture of the 3D scene is drawn as a GRID whose z comes from the host (SRRenderer::FrameGrids[GridIndex]) instead of a flat quad. -1 = the flat quad.
    int       GridIndex = -1;

    // Stage 09 (SR_SetLastEmitterPicture): the picture of a PICTURE emitter (shape 8). PicIndex >= 0 = an index into SRRenderer::FramePictures (its numbers); the colour picture is PicColor (borrowed from the AuxExt cache like
    // the aux pictures), its depth / matte pictures travel as AuxDepth / AuxMatte, so the producer fence (AuxFence) and the consumer states (AuxCrossDepth / AuxCrossMatte / PicCross) are handled where the aux pictures already are.
    int       PicIndex = -1;
    ITexture* PicColor = nullptr;
    ITexture* PicCross = nullptr;

    // Blend mode (SR_SetLastDrawBlend; 0 = Normal = plain over): a flat / 3D picture or text layer is drawn alone into the isolate target and mixed with the canvas by this mode (Shaders/BlendShaders.h,
    // Frame/BlendComposite.cpp). On meshes / models it sits on the END marker of their isolate pair (a mesh draw itself is never marked). Not drawn in the scene view.
    int   Blend = 0;

    // Adjustment layer (SR_AddAdjustment): no picture of its own. When the canvas pass reaches it, everything drawn so far (the whole 3D scene and the 2D layers below it) is snapshotted and
    // drawn back through the layer's shader effect chain (SR_SetLastDrawEffects), mixed in by Opacity. Slot is -1, Model is unused.
    bool  IsAdjust = false;

    // Isolated 3D object (SR_BeginIsolate / SR_EndIsolate): two marker draws around the mesh / model-part draws of ONE object that carries shader effects (Motion Blur). When the canvas pass reaches the begin
    // marker the object is drawn into its own transparent target (same depth buffer as the canvas, so whatever is in front of it still hides it); at the end marker that target goes through the effect chain
    // the end marker carries (SR_SetLastDrawEffects) and is blended back over the canvas. Both have Slot -1 and Mesh -1. Not drawn in the scene view (the object is then drawn plain).
    bool  IsIsoBegin = false;
    bool  IsIsoEnd   = false;
    float StampDepth = -1.f; // end marker: canvas depth buffer value (0..1) the finished object is stamped into when depth of field is on (SR_SetLastDrawDepth); < 0 = none

    // Stage 11 (3D scene transitions):
    int   SceneRole         = -1;   // 0 = From, 1 = To: capture flat layer (+ effects) into PairRT[role], do not draw onto canvas
    int   LiveTexRole       = -1;   // model part: 0 = PairRT[0], 1 = PairRT[1], -1 = static BaseTexSrv
    int   MatteRole         = -1;   // 1 = capture layer into PairRT[1] as a Track Matte (do not draw onto canvas)
    int   MatteMode         = 0;    // 0 = none, 1 = Alpha, 2 = AlphaInverted, 3 = Luma, 4 = LumaInverted
    float SpecOverride      = -1.f; // >= 0 overrides MeshData::Specular
    float ShininessOverride = -1.f; // >= 0 overrides MeshData::Shininess
    bool  HasPbr            = false;
    float PbrBase[3]        = {1.f, 1.f, 1.f};
    float PbrMetallic       = 0.f;
    float PbrRoughness      = 0.5f;
    float PbrNormalStr      = 1.f;
    float PbrAoStr          = 1.f;
    float PbrEmissive[3]    = {};
    float PbrUvTiling       = 1.f;
    float PbrOpacity        = 1.f;
    int   PbrTex[7]         = {}; // 1-based handles: albedo, metallic, roughness, normal, ao, emissive, opacity (0 = none)
    bool  IsSceneBegin      = false;
    bool  IsSceneEnd        = false;
    Mat4  SceneCamera;              // viewProj (row-major) active inside the scene block
    float SceneEye[4]       = {};   // xyz = world eye, w = 1 (perspective)
    int   SceneLightsIndex  = -1;   // >= 0: index into SRRenderer::FrameSceneLights (-1 = keep timeline lights)

    // GPU text layer (SR_AddLayerText)
    bool   IsText          = false;
    bool   TextOverlap     = false;
    int    TextWidth       = 0;
    int    TextHeight      = 0;
    Uint32 TextFirstVertex = 0;
    Uint32 TextVertexCount = 0;

    // GPU drop shadow (SR_SetLastTextShadow): the glyph mask quads (vertices after the layer's own, never drawn directly) and how to grow / blur them.
    Uint32   ShadowFirstVertex = 0;
    Uint32   ShadowVertexCount = 0;   // 0 = the layer has no GPU shadow
    float    ShadowBlur        = 0.f; // Gaussian sigma in layer pixels
    float    ShadowSpread      = 0.f; // grow radius in layer pixels
    float    ShadowScale       = 2.f; // shadow picture pixels per layer pixel
    uint64_t ShadowKey         = 0;   // hash of the mask quads and the parameters (the cache key)
    bool     ShadowReady       = false; // set by PrepareTextShadows: the slot's ShadowTex holds this draw's shadow

    // Flat layers inside a shader transition (SR_SetLastDrawTransition). TransEffect 0 = none.
    int   TransEffect = 0;
    float TransProgress = 0.f;
    float TransIncoming = 0.f;
    float TransPartner = 0.f;
    float TransSeed = 0.f;
    float TransAspect = 1.f;
    float TransCover = 1.f; // 1 = the arriving clip hides the leaving one completely (it stays solid underneath), 0 = it does not (it goes away by itself)
    float TransParams[4] = {};

    // Stage 03 pair transitions (SR_SetLastDrawPairTransition). PairRole -1 = none, 0 = the leaving clip, 1 = the arriving clip. Both roles of one transition carry the same PairId; they are queued back to back.
    int   PairRole = -1;
    int   PairId = 0;
    int   PairEffect = 0;
    float PairProgress = 0.f;
    float PairSeed = 0.f;
    float PairTime = 0.f;
    float PairDuration = 0.f;
    float PairAspect = 1.f;
    float PairHasFrom = 1.f; // 0 = Head transition (no leaving clip), 1 = there is one
    float PairHasTo = 1.f;   // 0 = Tail transition (no arriving clip)
    float PairParams[16] = {};
    std::shared_ptr<const TransExtData> TransExt; // SR_SetLastDrawTransitionExtras: null = <= 4 (layer) or <= 16 (pair) params

    // Flat layers carrying shader effects (SR_SetLastDrawEffects): FxCount 0 = none. FxIds are the host's effect indices, in chain order.
    int   FxCount = 0;
    int   FxIds[kMaxFx] = {};
    float FxParams[kMaxFx][kFxFloats] = {};
    float FxTime = 0.f;
    float FxAspect = 1.f;
    std::shared_ptr<const FxMaskData> FxMasks; // SR_SetLastDrawEffectMasks: null = no effect of the chain has a mask
    std::shared_ptr<const FxExtData>  FxExt;   // SR_SetLastDrawEffectExtras: null = no effect of the chain has more than kFxFloats floats (the usual case: nothing extra is uploaded, nothing extra is bound)
};

// Stage 05: what an EFFECT pass tells its shader about the aux pictures (kPSAuxDecl): g_TParams.x = 1 when the depth picture is bound, .y = 1 when the matte is the input picture's alpha, 2 when a matte picture is bound.
// g_TParams is a transition's own input and unused in every effect pass; a pass that carries a transition never calls this.
inline void FillAuxConsts(Consts& c, const DrawCmd& d)
{
    c.TParams[0] = (d.AuxFlags & 1) ? 1.f : 0.f;
    c.TParams[1] = (d.AuxFlags & 4) ? 2.f : ((d.AuxFlags & 2) ? 1.f : 0.f);
    c.TParams[3] = (d.TmpArr && d.TmpCount > 0) ? 112.f + (float)d.TmpMin : 0.f; // Stage 08 (kPSTimeDecl): 0 = no frames, else 112 + the first offset of the window
}

// Stage 06: one pass of a multi pass effect (SRPassDesc in SceneRenderer.h, checked and copied by SR_RegisterEffectPasses)
struct SubPass
{
    std::string Name;                // "bright": SPARKY_PASS_<NAME> in the shader
    std::string Entry;               // the HLSL function, float4 Entry(EffectInput e)
    float       Scale      = 1.f;    // size of the pass texture relative to the node's input size (0.0625 .. 1)
    int         Input      = -1;     // -1 = the effect's input picture, else the index of an EARLIER pass
    int         ExtraCount = 0;      // extra textures (FetchPass), 0..3
    int         Extra[3]   = {-1, -1, -1}; // indices of earlier passes
    int         Format     = 0;      // 0 = RGBA16F, 1 = R11G11B10F (opaque pyramids)
};

// One shader effect the host registered (SR_RegisterEffectShader): its HLSL. Its pipelines are built per PASS of a chain (see SRRenderer::GetFusedPso).
struct ShaderEffect
{
    std::string Source;           // the .hlsl text defining float4 Effect(EffectInput e)
    bool        Failed = false;   // it does not compile (alone or in a chain): it is left out of every chain
    std::string Error;            // compiler output when it failed (SR_GetEffectError)
    bool        GpuGaussian = false; // its source carries the marker "sparky:gpu-gaussian": it is a host node of the pass chain (the GPU Gaussian blur, Frame/GaussianBlur.cpp), not a shader
    bool        UsesPad     = false; // its source carries the marker "sparky:pad": the layer's quad is drawn bigger for it (the effect maps its uv back), so its pass works in padded picture space (picture + room)
    bool        UsesDepth   = false; // Stage 05: its source carries `sparky:depth` (FetchDepth / DepthNormal)
    bool        UsesMatte   = false; // Stage 05: `sparky:matte` (FetchMatte)
    bool        UsesBackdrop  = false; // Stage 07: `sparky:backdrop` (FetchBackdrop): the host copies the canvas under the layer before its last pass is drawn (Frame/Backdrop.cpp)
    float       BackdropReach = 0.10f; // Stage 07: how far the effect looks beyond the layer's quad, as a fraction of the quad's longer side (`sparky:backdrop-reach <percent>`)
    bool        CutsPixels  = false; // its source carries the marker "sparky:cuts": it turns parts of the picture transparent (Crop, Round Corners, Chroma Key). On a 3D object the depth of those pixels must not stay in the scene, see isoOwnDepthWanted (Frame/RenderCanvas.cpp)
    // Stage 1 of the multi pass plan (Frame/ChainPlanner.h): classified once in SR_RegisterEffectShader on the final source as registered; the planner (Frame/ChainPlanner.h) splits every chain into passes with them.
    bool        SamplesInput    = false; // the code (comments stripped) calls Fetch(...): such an effect must be the first of its pass
    bool        Animated        = false; // uses e.time, or the host rewrites its values every frame (sparky:motion / sparky:automotion)
    bool        PointwiseMarker = false; // its source carries sparky:pointwise
    int         FetchCalls      = 0;
    std::string ClassLine;               // the line the EffectPerformance log prints for it (FormatEffectClass)
    // Stage 06: a MULTI PASS effect (its source carries `sparky:multipass`, the pass table comes with SR_RegisterEffectPasses). It has no `Effect` function: every pass names an entry, and the planner makes the
    // effect a NODE of the chain (Frame/MultiPass.cpp). Until a valid pass table is registered it counts as failed (Error says so).
    bool                  MultiPass = false;
    std::vector<SubPass>  Passes;
};

// ---- Stage 2 of the multi pass plan (Frame/PassExecutor.cpp) ----
// One texture of the effect pass pool: RGBA16F, premultiplied colour, a pass's output. Pooled by SIZE: a scratch texture is handed back as soon as the next pass has read it, the texture that holds the
// INPUT of a layer's final pass stays taken until the end of the frame (the canvas pass reads it). Each entry keeps one shader resource binding per constant buffer it was used with (g_TexA = this texture).
struct PoolTex
{
    struct SrbEntry
    {
        RefCntAutoPtr<IBuffer>                Cb;  // the layer slot's constant buffer the binding was made for (held, so the pointer cannot be reused by another buffer)
        RefCntAutoPtr<IShaderResourceBinding> Srb;
    };
    RefCntAutoPtr<ITexture> Tex;
    std::vector<SrbEntry>   Srbs;
    int                     W = 0, H = 0;
    bool                    Busy      = false; // taken by a layer this frame
    uint64_t                LastFrame = 0;
    int                     CacheSlot = -1;    // Stage 9: >= 0 = this texture is the kept result of that slot's passes (FxCache[slot]); it stays Busy from frame to frame until the cache lets go of it
    uint64_t Bytes() const { return Tex ? (uint64_t)W * (uint64_t)H * 8ull : 0ull; } // RGBA16F
};

// ---- Stage 9: the static result cache (Frame/PassExecutor.cpp). What the passes BEFORE the last one of a layer made, kept in a pool texture for as long as nothing they depend on has changed: the picture, the
// parameters / masks of the effects in those passes, the time (only when one of them is animated), the pass size, the pipelines. A still image, a paused clip, a text that does not move or a layer whose
// animation only touches its last pass then costs ZERO texture passes. One entry per slot; the pool texture holds the pixels.
struct FxCacheEntry
{
    bool     Valid    = false;
    uint64_t Hash     = 0;    // see the key in PrepareChainPasses
    int      Pool     = -1;   // index into TexPool (that entry has CacheSlot == this slot)
    int      W = 0, H = 0;
    uint64_t LastUsed = 0;    // SRRenderer::PassRunId of the last hit / store (one run = one PrepareChainPasses, i.e. one render of the queue: SR_Redraw renders the same FrameId again)
};

// Stage 3: the size a layer's pass textures had last frame (per slot), so an animated zoom does not make a new texture every frame (hysteresis, see BucketDim in Frame/PassExecutor.cpp).
struct MpSizeMemory
{
    int W = 0, H = 0;
};

// Per draw of a frame: what the pass renderer did with it.
struct MpDraw
{
    bool  Considered = false; // the layer carries effects and was looked at by the multi pass renderer this frame
    bool  Active     = false; // the layer is drawn by the passes: its pass(es) before the last one were drawn into textures, the canvas pass draws the last one (FinalPso) from FinalSrb
    bool  OnePass    = false; // the plan has ONE pass: nothing to run before the canvas pass, the layer is drawn straight onto the canvas with that pass (GetOnePassPso)
    int   Passes     = 0;     // passes of the plan
    int   PassesRan  = 0;     // passes that really wrote a texture this frame (a pass whose pipeline could not be built is skipped)
    int   Skipped    = 0;     // passes skipped because their pipeline could not be built (their effects are marked failed)
    int   W = 0, H = 0;       // size of the pass textures (Stage 3: from the layer's size on the canvas, never above the source; export = the source's own size)
    int   SrcW = 0, SrcH = 0; // size of the layer's own picture (pass 0 reads it)
    bool  Degraded = false;   // the pass size was lowered to keep the pass pool inside SPARKYEDIT_FX_POOL_MB (preview only)
    bool  Depth = false;      // Stage 5: the last pass is the depth tested pipeline (a picture of the 3D scene / the scene view)
    float PadX = 0.f, PadY = 0.f;                // Stage 4: the layer's room per side (picture widths / heights): every pass texture and the last pass's quad cover the picture plus this room (0 = none)
    float InPadX = 0.f, InPadY = 0.f;            // Stage 4: the room of what the LAST pass reads: PadX / PadY when it is a pass texture, 0 when it is the layer's own picture
    int   FullW = 0, FullH = 0;                  // Stage 4: the padded picture's own size (picture + room): the pass textures never get bigger than this
    float Layout = 0.f, Hd = 0.f;                // Mode.x / Mode.y of the final draw: -1 when it reads a pass texture, else the source's own layout
    IShaderResourceBinding* FinalSrb = nullptr;  // what the final pass reads as g_TexA (a pool texture, or the layer's own picture when no texture pass ran)
    IPipelineState*         FinalPso = nullptr;  // the pipeline of the final pass (null: no usable effect in it, the texture is drawn plain)
    FxMask                  FinalKept;           // which of FinalFx made it into FinalPso
    std::vector<int>        FinalFx;             // chain indices of the effects of the final pass (request order of FinalPso)
    bool  Present   = false;  // Stage 6: the plan ends with a Gaussian Blur (a host pass): the last pass is an empty "present" pass, the canvas pass draws the blur's result plain (FinalPso stays null on purpose)
    int   HostRan   = 0;      // Stage 6: Gaussian Blur nodes that really blurred this frame
    int   HostIdle  = 0;      // Stage 6: Gaussian Blur nodes whose radius is 0: the picture went through unchanged
    int   MultiRan  = 0;      // Stage 06: multi pass effect nodes that ran
    int   MultiSub  = 0;      // Stage 06: sub-passes they drew
    bool  IsTransition = false; // Stage 7: the last pass is the layer's TRANSITION (FinalPso = its pass pipeline, Fetch = the texture the effects made): effects first, transition last
    bool  Compiling = false;    // Stage 8: a pipeline of this layer's passes is still compiling in the background: those passes were skipped this frame
    int   CacheState = 0;       // Stage 9: 0 = not looked at, 1 = MISS (the passes ran and their result was kept), 2 = HIT (the kept result was used: no texture pass ran), 3 = not kept (CacheWhy says why)
    int   CacheSaved = 0;       // Stage 9: texture passes a HIT did not have to run
    std::string CacheWhy;       // Stage 9: why the layer's result is not kept (a blur node, still compiling, unknown picture ...)
    bool  Hold      = false;    // Stage 8: ... and the layer cannot be drawn without them (its quad has room that only a pad pass fills): it is not drawn this frame (no slower shader ever stands in)
    std::string             WhyPlain;            // non empty: why the layer is NOT drawn by the passes (its effects do not run this frame, the layer is drawn plain; the report prints this reason)
};

// Stage 5: a layer whose passes run INLINE inside the canvas pass (adjustment layers: the source is the canvas snapshot; isolated 3D objects: the source is the isolate target). Their source only exists when
// the canvas pass reaches them, so their texture passes cannot be drawn before it (PrepareChainPasses): Frame/InlinePasses.cpp draws them at that moment (the canvas is unbound for it, exactly as the snapshot copy
// already needs) and hands the draw of the LAST pass back to the canvas pass.
struct InlineChain
{
    bool  Wanted   = false;  // the plan has two or more passes and everything the inline path needs: the caller draws the layer from the passes
    bool  Ok       = false;  // InlineChainRun succeeded: Srb / Pso / Fx / Kept are the final pass
    bool  OnePass  = false;  // the plan has ONE pass (reported as MULTI, nothing to run before the canvas pass)
    int   Passes   = 0;      // passes of the plan
    int   Ran      = 0;      // texture passes that really ran
    int   Skipped  = 0;      // texture passes skipped because their pipeline could not be built
    int   W = 0, H = 0;      // size of the pass textures
    int   FullW = 0, FullH = 0; // the canvas' own size (what "the picture's own size" means for these layers)
    bool  Degraded = false;  // preview only: the pass size was lowered to keep the pool inside SPARKYEDIT_FX_POOL_MB
    bool  Compiling = false; // a pipeline of the chain is still compiling in the background: the caller draws the layer WITHOUT effects this frame
    int   Tex      = -1;     // pool texture the final pass reads (released by InlineChainEnd)
    float Layout   = 0.f;    // Mode.x of the final draw
    IShaderResourceBinding* Srb = nullptr; // what the final pass reads as g_TexA
    ITexture*               FinalTex = nullptr; // texture bound as g_TexA in Srb (IsoRT/AdjSnap, pool tex, or blur result)
    IPipelineState*         Pso = nullptr; // the pipeline of the final pass (canvas variant)
    IPipelineState*         PsoDepth = nullptr; // the same pass, depth tested + written (variant 2): used to stamp an isolated object's depth for the depth of field; null = not available
    FxMask                  Kept;          // which of Fx made it into Pso
    std::vector<int>        Fx;            // chain indices of the effects of the final pass (request order of Pso)
    bool                    Present  = false; // Stage 6: the chain ends with a Gaussian Blur: Pso is the plain layer pipeline and Srb the blur's result (nothing else to run)
    int                     HostRan  = 0;     // Stage 6: Gaussian Blur nodes that blurred
    int                     HostIdle = 0;     // Stage 6: Gaussian Blur nodes with radius 0 (passed through)
    int                     MultiRan = 0;     // Stage 06: multi pass effect nodes that ran
    int                     MultiSub = 0;     // Stage 06: their sub-passes
    std::string             Why;           // non empty: why the layer does NOT run as passes (its effects do not run this frame)
};

// The working textures of the GPU Gaussian blur of ONE draw (Frame/GaussianBlur.cpp). Level j is the picture reduced 2^j times; the Gaussian runs on level k, k chosen from the sigma.
// All of them are RGBA16F with premultiplied colour. They live as long as the draw keeps the same source size and level, and are pooled by draw index.
constexpr int kBlurMaxLevels = 5; // at most 5 reductions (sigma up to 8 * 32 texels stays within a 3 sigma = 120 texel kernel)
constexpr float kBlurMaxLevelSigma = 8.f; // widest Gaussian run on a (reduced) picture, in its own texels
// How many 2x2 reductions a blur of this sigma (texels of the picture it blurs) needs so that the Gaussian runs with a sigma of at most kBlurMaxLevelSigma (the single place that decides it: Frame/GaussianBlur.cpp, Frame/PassExecutor.cpp)
inline int BlurLevelsFor(float sigmaFull)
{
    int k = 0;
    while (k < kBlurMaxLevels && sigmaFull / (float)(1 << k) > kBlurMaxLevelSigma)
        ++k;
    return k;
}
struct BlurWork
{
    RefCntAutoPtr<ITexture>               Chain[kBlurMaxLevels - 1]; // levels 1 .. k-1 (only what k needs)
    RefCntAutoPtr<IShaderResourceBinding> ChainSrb[kBlurMaxLevels - 1];
    RefCntAutoPtr<ITexture>               P[2];                      // level k, ping pong: the horizontal pass writes P[1], the vertical pass writes P[0] = the result
    RefCntAutoPtr<IShaderResourceBinding> PSrb[2];
    RefCntAutoPtr<ITexture>               MaskSrc, MaskOut;          // full-res premultiplied source (when input is not already one) and masked composite output, allocated lazily
    RefCntAutoPtr<IShaderResourceBinding> MaskCompSrb;               // g_TexA = unblurred premul, g_TexB = P[0], Constants = Cb
    ITexture*                             MaskCompTexA = nullptr;
    ITexture*                             MaskCompTexB = nullptr;
    ITexture*                             ResultKey = nullptr;
    RefCntAutoPtr<IShaderResourceBinding> ResultSrb;                 // g_TexA = ResultKey (P[0] or MaskOut), Constants = the slot's own buffer: what the layer is finally drawn with
    RefCntAutoPtr<IBuffer>                ResultCb;                  // the buffer ResultSrb was made for
    RefCntAutoPtr<IBuffer>                Cb;                        // constants of the passes that read these textures
    int                                   SrcW = 0, SrcH = 0, Levels = -1;
    uint64_t                              LastFrame = 0;
};

// Stage 6: what a Gaussian Blur node of a chain hands to the next pass (SRRenderer::RunHostBlurPass)
struct HostBlurResult
{
    IShaderResourceBinding* Srb  = nullptr; // g_TexA = the blurred texture (premultiplied RGBA16F, Mode.x = -1), Constants = the buffer the node was asked to use
    ITexture*               Tex  = nullptr; // w.P[0] (premultiplied RGBA16F)
    int                     W = 0, H = 0;   // size of that texture (the picture reduced 2^k times)
    bool                    Idle = false;   // radius 0: nothing was drawn, the input goes on unchanged
    const char*             Why  = "";      // when RunHostBlurPass returned false: what went wrong (static string)
};

// Stage 06: the textures of ONE multi pass effect node (SRRenderer::MultiWorks, indexed by the order of the nodes in a frame). All of them cover the same extent as the node's input.
struct MultiWork
{
    static constexpr int kMax = 8;
    RefCntAutoPtr<ITexture>               Tex[kMax];                   // the output of every sub-pass
    RefCntAutoPtr<IShaderResourceBinding> Srb[kMax];                   // the binding sub-pass i is DRAWN with when it needs textures (g_TexA = input, g_TexB / g_TexC / g_AuxMatte = extras)
    const void*                           SrbKey[kMax][4] = {};        // the textures Srb[i] was made for (a binding is made again when one changes)
    RefCntAutoPtr<ITexture>               SrcCopy;                     // premultiplied RGBA16F copy of the node's input (only when a pass needs `source` together with extras and the input is no texture)
    RefCntAutoPtr<IShaderResourceBinding> ResultSrb;                   // g_TexA = the last pass's texture, Constants = ResultCb: what the NEXT pass of the layer reads
    RefCntAutoPtr<IBuffer>                ResultCb;
    const void*                           ResultKey = nullptr;         // the texture ResultSrb was made for
    RefCntAutoPtr<IBuffer>                Cb;                          // constants of the sub-passes that read textures
    int                                   W[kMax] = {}, H[kMax] = {};
    int                                   Effect = -1, BaseW = 0, BaseH = 0, Count = 0;
    uint64_t                              LastFrame = 0;
};

// What a multi pass node hands to the next pass (SRRenderer::RunMultiPassNode)
struct MultiPassResult
{
    IShaderResourceBinding* Srb = nullptr;  // g_TexA = the last sub-pass's texture (premultiplied RGBA16F, Mode.x = -1), Constants = the buffer the node was asked to use
    int                     W = 0, H = 0;   // its size
    int                     Ran = 0;        // sub-passes drawn
    uint64_t                Pixels = 0;
    bool                    Skipped = false; // nothing drawn (a pipeline is still compiling): the input goes on unchanged
    const char*             Why = "";       // when RunMultiPassNode returned false: what went wrong (static string)
};

// One built chain: the pipeline of "this transition (0 = none) + these effects in this order"
struct EffectChain
{
    RefCntAutoPtr<IPipelineState> Pso;     // null when it could not be built
    FxMask                        Kept;     // bit k set = the k-th effect of the requested list is part of the pipeline (failed ones are left out)
    // Stage 8: a pipeline built asynchronously (SPARKYEDIT_FX_ASYNC, the viewer's renderer only) exists at once but may still be compiling. Nothing draws with it until it is READY (GetFusedPso answers null meanwhile).
    bool                          Pending = false;  // created asynchronously and not resolved yet
    double                        StartMs = 0.0;    // when it was handed to the compiler threads (NowMs); < 0 = its failure was already reported
    bool                          Warm    = false;  // asked for by the start up warm up, not by a layer
};

// One shader transition the host registered (SR_RegisterTransitionShader): its HLSL and, once first used, its pipeline.
struct TransitionEffect
{
    std::string                    Source;      // the .hlsl text defining float4 Transition(TransitionInput t)
    RefCntAutoPtr<IPipelineState>  Pso;         // built on first use (a compile hitch once, never at startup)
    bool                           Tried  = false;
    bool                           Failed = false;
    std::string                    Error;       // compiler output when it failed (SR_GetTransitionError)
    RefCntAutoPtr<IPipelineState>  PsoMp;       // Stage 7: the same transition as the LAST PASS of a layer with effects (padded picture space, Fetch = the texture of the effects). Built on first use
    bool                           TriedMp  = false;
    std::string                    ErrorMp;     // why PsoMp could not be built (the plain transition above may still work)
    // Stage 03: the same source used as a PAIR transition (`Transition(PairInput t)`, both clips in one pass). Built asynchronously on first use; the cross dissolve pair pipeline stands in until it is READY.
    RefCntAutoPtr<IPipelineState>  PsoPair;
    bool                           TriedPair = false;
    bool                           PairLogged = false; // the one-line log of a fallback was written
};

// Culling distance: true when a (not corner pinned) mesh / model draw lies entirely farther than 'dist' from the eye. Same bounding sphere for every draw.
inline bool DrawBeyondDistance(const DrawCmd& d, const float* eye, float dist)
{
    if (d.Warped || d.Mesh < 0)
        return false;
    const float* m  = d.Model.m;
    const float  n0 = std::sqrt(m[0] * m[0] + m[1] * m[1] + m[2] * m[2]);
    const float  n1 = std::sqrt(m[4] * m[4] + m[5] * m[5] + m[6] * m[6]);
    const float  n2 = std::sqrt(m[8] * m[8] + m[9] * m[9] + m[10] * m[10]);
    const float  r  = d.Mesh == 0 ? 0.5f * std::sqrt(n0 * n0 + n1 * n1 + n2 * n2) : 0.5f * std::max(n0, std::max(n1, n2));
    const float  dx = m[12] - eye[0], dy = m[13] - eye[1], dz = m[14] - eye[2];
    return std::sqrt(dx * dx + dy * dy + dz * dz) - r > dist;
}

// Fills m's bounding box from `count` vertices whose position is the first 3 floats of each `strideFloats` floats. Leaves HasBounds false for empty / non finite data.
inline void ComputeMeshBounds(MeshData& m, const float* verts, int count, int strideFloats)
{
    m.HasBounds = false;
    if (!verts || count <= 0 || strideFloats < 3)
        return;
    float lo[3] = {1e30f, 1e30f, 1e30f}, hi[3] = {-1e30f, -1e30f, -1e30f};
    for (int i = 0; i < count; ++i)
    {
        const float* p = verts + (size_t)i * (size_t)strideFloats;
        for (int k = 0; k < 3; ++k)
        {
            if (!std::isfinite(p[k]))
                return;
            lo[k] = std::min(lo[k], p[k]);
            hi[k] = std::max(hi[k], p[k]);
        }
    }
    for (int k = 0; k < 3; ++k)
    {
        m.BoundMin[k] = lo[k];
        m.BoundMax[k] = hi[k];
    }
    m.HasBounds = true;
}

// Frustum culling: true when the draw's bounding box lies completely outside the left / right / top / bottom planes of `camera` (world -> clip, row vectors, the matrix the draw is
// rendered with). Homogeneous outcodes of the 8 transformed corners: valid for any w sign (a box behind the eye is outside the x / y planes too or is kept). Conservative:
// corner pinned draws, unknown bounds and anything non finite are never culled; near / far planes are not tested (the depth range is folded into the camera matrix).
inline bool DrawOutsideFrustum(const DrawCmd& d, const MeshData& m, const Mat4& camera)
{
    if (d.Warped || d.Mesh < 0 || !m.HasBounds)
        return false;
    const float* M = d.Model.m;
    const float* C = camera.m;
    unsigned     all = 0xF; // bit set = every corner so far is outside that plane (L, R, B, T)
    for (int c = 0; c < 8; ++c)
    {
        const float lx = (c & 1) ? m.BoundMax[0] : m.BoundMin[0];
        const float ly = (c & 2) ? m.BoundMax[1] : m.BoundMin[1];
        const float lz = (c & 4) ? m.BoundMax[2] : m.BoundMin[2];
        const float wx = lx * M[0] + ly * M[4] + lz * M[8] + M[12];
        const float wy = lx * M[1] + ly * M[5] + lz * M[9] + M[13];
        const float wz = lx * M[2] + ly * M[6] + lz * M[10] + M[14];
        const float ww = lx * M[3] + ly * M[7] + lz * M[11] + M[15];
        const float cx = wx * C[0] + wy * C[4] + wz * C[8] + ww * C[12];
        const float cy = wx * C[1] + wy * C[5] + wz * C[9] + ww * C[13];
        const float cw = wx * C[3] + wy * C[7] + wz * C[11] + ww * C[15];
        if (!std::isfinite(cx) || !std::isfinite(cy) || !std::isfinite(cw))
            return false;
        const float eps = 1e-4f * std::fabs(cw) + 1e-6f; // small guard band: never cull something that merely touches the edge
        unsigned    out = 0;
        if (cx < -cw - eps) out |= 1;
        if (cx > cw + eps)  out |= 2;
        if (cy < -cw - eps) out |= 4;
        if (cy > cw + eps)  out |= 8;
        all &= out;
        if (!all)
            return false;
    }
    return all != 0;
}
