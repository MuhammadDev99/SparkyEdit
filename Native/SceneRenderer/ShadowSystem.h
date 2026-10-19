// ShadowSystem: the ONE place that plans, sizes, caches and draws shadows, for every kind of light.
//
// Before this existed the sun and the point light each had their own shadow pipeline inside SceneRenderer.cpp (their own caster loops, their own resolution rules,
// their own redraw rules, their own softness mapping). Now a light only has to say how it sees the scene, and everything else is shared:
//
//     SRLight -> [light planner: sun / point]  ->  views (a matrix + a rectangle of the map + the casters it draws)
//                                                    |
//                          shared: caster gathering + distance culling, screen driven resolution, softness, bias,
//                                  per view change detection (hash + rectangle), incremental redraw, stats log
//                                                    |
//                                  IShadowBackend (the GPU: SceneRenderer.cpp)
//
//   * A SUN is a set of up to 4 CASCADES: orthographic views, each a square tile of the map, all centred on the camera (the "focus") and snapped to a grid so they do not shimmer.
//     How sharp a cascade is depends ONLY on the settings (resolution level, max distance, the distance -> quality curve), never on how many objects are in the scene or how big
//     the scene is. Nearer cascades cover less ground with the same number of texels, so they are sharper. Past the max distance there are no shadows (they fade out).
//   * A POINT LIGHT is six perspective views (cube faces, 3 x 2 in the same map), each a square tile of the map.
//   * The quality level (Settings.MaxSize = N) is the size of the sun's map (N x N texels, shared by the cascades). The point light's faces are sized from the casters' bounding
//     sphere (a texel as big as a one cascade sun map over the scene would give at the middle of the scene); it does not follow the camera.
//     Both skip the GPU entirely when nothing changed, both redraw only the changed rectangles of the changed views, both map the softness / bias settings the same way.
//
// To add another kind of light (spot, area...) write one planner function that fills View entries: nothing else needs to know.
//
// This file and ShadowSystem.cpp are plain C++ (no Windows, no Diligent): the planning can be unit tested with a mock IShadowBackend.
#pragma once

#include <cstddef>
#include <cstdint>
#include <vector>

#include "SceneMath.h"
#include "SceneRenderer.h" // SRLight

// A half open rectangle of texels of the shadow map
struct ShadowRect
{
    int X0 = 0, Y0 = 0, X1 = 0, Y1 = 0;
    bool operator==(const ShadowRect& o) const { return X0 == o.X0 && Y0 == o.Y0 && X1 == o.X1 && Y1 == o.Y1; }
};

// One shadow casting draw, as the scene hands it over (opaque meshes / model parts only: the scene decides who may cast).
struct ShadowCasterDesc
{
    const void* Handle = nullptr; // given back to IShadowBackend::DrawCaster
    int         Mesh   = -1;      // mesh id (0 cube, 1 sphere, 2 + n model part n): mixes into the change fingerprint, and picks the bounding radius (cube vs sphere)
    Mat4        Model{};          // world matrix
    bool        Warped = false;   // corner pinned: Warp holds where the 8 box corners end up (mesh space)
    float       Warp[8][3] = {};
};

struct ShadowSettings
{
    static constexpr int kCurveSamples = 64;

    ShadowSettings() { DefaultCurve(); }

    // The sun's distance -> quality graph. Quality[i] (0..1) is the wanted level of detail at the distance MaxDistance * u * u, where u = i / (kCurveSamples - 1)
    // (the graph's horizontal axis is the square root of the distance, so the near range, where it matters, gets most of the room). Only its SHAPE counts: the renderer
    // spends the whole map so that the size of a texel follows 1 / quality, as closely as 4 cascades allow. 1 = the sharpest, 0.5 = texels twice as big.
    float Quality[kCurveSamples] = {};
    // Absolute limits of the graph, in shadow texels per world unit (the graph's top = MaxResolution, its bottom = MinResolution; in between it is linear in the quality).
    // MaxResolution is a CAP: shadows are never sharper than this, however big the map is (the spare texels reach farther). If the map is too small for the graph, everything gets
    // coarser by the same factor. MaxResolution <= 0: relative mode (only the graph's shape counts, the whole map is spent: the sharpest possible).
    float MaxResolution  = 0.f;
    float MinResolution  = 1.f;
    float MaxDistance    = 100.f;  // world units from the focus (the camera): farther than this nothing receives a sun shadow (it fades out over the last 15%)

    // 1 / distance, the way a screen sees things: the same number of shadow texels per screen pixel everywhere. Flat for the first 2% of the distance.
    void DefaultCurve()
    {
        for (int i = 0; i < kCurveSamples; ++i)
        {
            const float u = (float)i / (float)(kCurveSamples - 1);
            const float d = u * u;
            Quality[i]    = d < 0.02f ? 1.f : 0.02f / d;
            if (Quality[i] < 0.02f)
                Quality[i] = 0.02f;
        }
    }

    bool  Enabled        = false;
    float Strength       = 0.85f;  // 0..1 how dark a shadow is
    float Softness       = 0.35f;  // 0..1 width of the edge
    float BiasScale      = 1.f;    // multiplies the depth bias and the normal offset
    float Smoothing      = 0.5f;   // 0..1 edge smoothing (the receiver shader's blur-then-sharpen)
    int    MaxSize       = 2048;   // the quality level (512..16384): the sun's map is exactly this many texels across (shared by the cascades, 2 x 2 tiles of MaxSize / 2; a single
                                   // cascade uses all of it). A point light's map is three faces wide, each sized from the casters' bounding sphere (it can be bigger than MaxSize, never above 16384)
    bool   Adaptive      = false;  // legacy: the map followed the screen (made the shadow change while navigating). The renderer keeps it off, the planners ignore it
    float  TexelsPerPixel = 2.f;   // adaptive: shadow texels wanted per screen pixel of the most magnified object
    bool   Incremental   = true;   // keep the map between frames and redraw only what changed
    float  FitMargin     = 0.08f;  // legacy (the sun used to be fitted to the casters); unused now
    bool   StatsLog      = false;  // one line per second into SceneRenderer_shadow.log
};

// The camera the shadows are for (what the screen can show decides the resolution; what is too far to be drawn is not a caster)
struct ShadowCamera
{
    Mat4  ViewProj{};             // world -> clip of the main camera
    int   CanvasW = 1, CanvasH = 1;
    float Eye[3]  = {0.f, 0.f, 1e4f};
    bool  Cull    = false;        // objects completely farther than CullDistance from Eye are not casters
    float CullDistance = 0.f;
    float Focus[3] = {0.f, 0.f, 0.f}; // the point the sun's cascades are centred on (the camera's position; for an orthographic camera the middle of the picture)
    bool  HasFocus = false;       // false: the middle of the casters is used
};

// What the receiving pixel shader needs (uploaded by the renderer with the other light constants)
struct ShadowConstants
{
    bool  Active = false;         // this frame has a map
    int   Light  = -1;            // index of the light that casts
    float VP[16] = {};            // sun: world -> map clip. Point light: identity (the cube lookup works from directions)
    float Info[4]  = {-1.f, 0.f, 0.f, 0.f};  // x light index (-1 none), y 1 = cube map, z strength, w depth bias
    float Info2[4] = {0.f, 0.f, 1.f, 1.f};   // x map size, y world size of a texel, z bias scale, w filter width in texels
    float CubeNear = 0.05f, CubeFar = 1.f, CubeFace = 1.f; // point light only

    // Sun cascades (Cascades = 0 for a point light)
    static constexpr int kMaxCascades = 4;
    int   Cascades = 0;
    float CascVP[kMaxCascades][16]  = {};   // world -> that cascade's clip space
    float CascRect[kMaxCascades][4] = {};   // x, y: the tile's first texel in the map, z: tile side in texels
    float CascInfo[kMaxCascades][4] = {};   // x: world size of a texel, y: depth bias, z: radius around the focus this cascade serves, w: width of the blend into the next one
    float Focus[4] = {0.f, 0.f, 0.f, 1.f};  // xyz: the focus, w: max shadow distance
};

// What the last Render did (for the log and for tests)
struct ShadowFrameInfo
{
    enum LightKind { None = 0, Sun = 1, Point = 2 };
    enum RedrawMode { Kept = 0, Partial = 1, Full = 2 };
    int    Light      = None;
    int    Mode       = Kept;
    int    Views      = 0;
    int    Casters    = 0;   // eligible casters in the scene
    int    DrawCalls  = 0;   // caster draws submitted to the backend
    int    MapSize    = 0;
    int    FaceSize   = 0;   // point light: side of one cube face
    int    Cascades   = 0;   // sun: number of cascades in use
    float  CascadeRadius[4] = {0.f, 0.f, 0.f, 0.f}; // sun: radius each one serves
    float  CascadeTexel[4]  = {0.f, 0.f, 0.f, 0.f}; // sun: world size of one texel in each
    double DirtyFraction = 0.0;
};

// The GPU side of the shadow pass. SceneRenderer.cpp implements it with Diligent; a test implements it with a mock.
class IShadowBackend
{
public:
    virtual ~IShadowBackend() = default;
    virtual int      TextureSize() const  = 0;   // side of the (square) depth texture that exists right now
    virtual uint32_t TextureEpoch() const = 0;   // changes whenever the texture was recreated (its content is then gone)
    virtual bool     ResizeTexture(int size) = 0; // false: could not (out of memory), the old texture stays
    virtual bool     CanClearRect() const = 0;   // a scissored depth reset exists (needed for incremental redraw)
    virtual void     BeginPass()  = 0;           // depth only render target = the map
    virtual void     ClearAll()   = 0;           // depth = 1 everywhere
    virtual void     SetViewport(const ShadowRect& r) = 0;
    virtual void     SetScissor(const ShadowRect& r)  = 0;
    virtual void     ClearRect(const ShadowRect& r)   = 0; // depth = 1 inside r (the viewport already covers r and the scissor is already r)
    virtual void     DrawCaster(const void* handle, const Mat4& viewProj) = 0; // depth only, with the current viewport / scissor
};

class ShadowSystem
{
public:
    ShadowSettings Settings;

    // Plans and draws this frame's shadow map. `lights` are the scene lights (the first `lightCount` count); a light may cast when RangePad[1] > 0.5:
    // the first such Sun, else the first such point light, is THE shadow light. After the call Constants() is what the shaders need.
    void Render(const std::vector<SRLight>& lights, int lightCount, const std::vector<ShadowCasterDesc>& casters, const ShadowCamera& cam, IShadowBackend& be);

    const ShadowConstants& Constants() const { return K_; }
    const ShadowFrameInfo& LastFrame() const { return Info_; }

    // Geometry changed under the casters (a model part was created / released): the map must be redrawn whole.
    void GeometryChanged() { ++Generation_; }
    // Settings.MaxSize changed (the host calls this every frame, only a real change does anything): the texture goes to the new level's size, a point light then regrows it.
    void ApplySettings(IShadowBackend& be);
    // Forget everything cached (the next frame redraws the whole map)
    void Invalidate() { PrevValid_ = false; Cascade_.Valid = false; BulbSideCap_ = 0; PrevRefTexel_ = 0.f; PrevUsedFs_ = 0; }

private:
    struct Sph
    {
        float c[3];
        float r;
    };
    struct Caster
    {
        const ShadowCasterDesc* D = nullptr;
        int      SphBegin = 0, SphEnd = 0; // its bounding spheres in spheres_ (one; a corner pinned object: its 8 pinned corners as points)
        float    C[3] = {0.f, 0.f, 0.f};   // one sphere around all of it
        float    R    = 0.f;
        uint64_t Hash = 0;                 // fingerprint of its state (mesh, matrix, corner pin)
    };
    struct View
    {
        Mat4  VP{};                        // world -> clip, what the casters are drawn with
        Mat4  ViewM{};                     // world -> the light's view space (the camera looks down -Z)
        bool  Persp = false;               // perspective (cube face) or orthographic (sun)
        float MidX = 0.f, MidY = 0.f, E = 1.f; // ndc.x = (x / (persp ? depth : 1) - MidX) / E, the same for y
        ShadowRect       Region;           // the texels of the map this view owns
        std::vector<int> Casters;          // indices into casters_ that this view draws
    };
    struct Rec
    {
        uint64_t   Hash;
        ShadowRect Rect;
    };
    struct ViewState // a view as it was drawn into the map
    {
        Mat4             VP{};
        ShadowRect       Region;
        std::vector<Rec> Recs;
    };
    struct Ext
    {
        float x0 = 1e30f, x1 = -1e30f, y0 = 1e30f, y1 = -1e30f, z0 = 1e30f, z1 = -1e30f;
    };
    struct CascadePlan // where the sun's cascades end: a function of the settings only (never of the scene or the camera)
    {
        bool     Valid = false;
        float    Dmax = 0.f;
        int      MapSize = 0;
        uint64_t CurveHash = 0;
        float    MinRes = 0.f, MaxRes = 0.f;
        int      Count = 1;
        float    Radius[ShadowConstants::kMaxCascades] = {};
        float    Floor[ShadowConstants::kMaxCascades] = {}; // finest texel (world units) a cascade may have (absolute mode: the MaxResolution cap), 0 = no limit
    };

    // ---- scene (rebuilt every frame) ----
    bool GatherScene(const std::vector<ShadowCasterDesc>& descs, const ShadowCamera& cam);
    // ---- planners: one per kind of light. They fill views_ and K_ ----
    bool PlanSun(const SRLight& light, int li, const ShadowCamera& cam, IShadowBackend& be);
    bool PlanPoint(const SRLight& light, int li, const ShadowCamera& cam, IShadowBackend& be);
    // ---- shared by the planners ----
    bool  Magnification(const ShadowCamera& cam, const Sph& s, float& pxPerUnit, float p[3]) const;
    int   PickMapSize(float needTexels, int current) const;
    float FilterWidth(float texelsVsCeiling) const;
    Ext   MeasureOrtho(const Mat4& view, int sphBegin, int sphEnd) const;
    void  PlanCascades(float dmax, int mapSize);
    ShadowRect ProjectRect(const View& v, const Caster& c) const;
    // ---- shared executor: change detection, incremental redraw ----
    void Execute(IShadowBackend& be);
    void LogStats(const ShadowCamera& cam);

    std::vector<Caster> casters_;
    std::vector<Sph>    spheres_;
    float               centre_[3] = {0.f, 0.f, 0.f};
    float               R_ = 1.f;   // radius of a sphere around every caster
    std::vector<View>   views_;
    float               PrevRefTexel_ = 0.f; // point light: the sun texel the face was sized to match (a changed graph skips the hysteresis)
    int                 PrevUsedFs_ = 0;     // point light: the face size in use last frame (the map may be a little bigger than 3 faces)
    int                 PrevFace_ = 0;    // point light: the face size used last frame (kept while the wanted size stays close, so the cube is not reallocated for a texel of change)
    float               fsCeiling_ = 0.f; // point light: the face size in use (softness is relative to it)
    int                 BulbSideCap_ = 0; // point light: a map this big could not be allocated (out of video memory), 0 = no limit known
    int                 AppliedMax_ = 0;  // the Settings.MaxSize ApplySettings last acted on

    ShadowConstants K_;
    ShadowFrameInfo Info_;
    CascadePlan     Cascade_;

    // what the map holds
    bool                   PrevValid_ = false;
    int                    PrevSize_ = 0;
    uint32_t               PrevEpoch_ = 0;
    uint32_t               PrevGen_ = 0;
    std::vector<ViewState> Prev_;
    uint32_t               Generation_ = 0;

    // stats log
    struct Stat
    {
        int    Frames = 0, Kept = 0, Partial = 0, Full = 0;
        double DirtySum = 0.0;
        int    Redraws = 0;
        long long Draws = 0;
        double CpuMs = 0.0;
        uint64_t NextLogMs = 0;
    } Stat_;
};
