// Frame/PassExecutor.cpp: the effect passes. One rule: Fetch(uv) inside an effect is "this effect's input picture".
//
// THE RULE: an effect that calls Fetch is therefore the FIRST effect of its pass, so that its input exists as a texture. The effects that only use their own pixel (e.color) are fused into the pass of the effect
// in front of them. No effect ever re-runs another effect. Frame/ChainPlanner.h has the planner (PlanChain): a pure function from a chain to its passes. Cost of a layer = the sum of its passes.
//
// What this file does, once per frame (PrepareChainPasses, after the text pre render and before the canvas pass starts):
//   for every flat layer (video, image, zero copy, text) that carries effects and whose plan has TWO OR MORE passes (pad, depth tested pictures, Gaussian Blur nodes and transitions included):
//     * every pass but the last is drawn into an RGBA16F texture of the pool (premultiplied colour); pass 0 reads the layer's own picture, pass k reads the texture of pass k - 1
//     * the last pass is NOT drawn here: the canvas pass (Frame/RenderCanvas.cpp) draws the layer's quad with the last pass's pipeline, reading the texture before it (Mode.x = -1: premultiplied)
//   a plan with ONE pass has nothing to run here: the canvas pass draws the layer with that pass's pipeline straight from its own picture (MpDraw::OnePass, GetOnePassPso).
//   Adjustment layers and isolated 3D objects run the same passes at the moment their source exists (Frame/InlinePasses.cpp).
//   A layer whose passes cannot run this frame (a texture could not be made, the transition does not build, ...) is drawn WITHOUT its effects, or, when its quad has room around the picture, not drawn at all
//   (drawn plain it would be stretched over the bigger quad). The reason is kept in MpDraw::WhyPlain and printed in the effect report ("M ... why=<reason>"). No slower shader ever stands in.
//
// Pass size and memory budget:
//   * Preview: the pass size follows the layer's size on the canvas (the lengths of the quad's two edges in canvas pixels x quality), never above the layer's own picture, at most 4096, at least 64,
//     rounded up to a multiple of 64 with hysteresis (a texture is only made smaller when the layer shrank by 128 or more), so an animated zoom does not make a new texture every frame.
//   * Export (SR_SetFinalQuality(1)): the pass size is the source's own size, quality 1, nothing reduced.
//   * Budget SPARKYEDIT_FX_POOL_MB (default 1536): what a frame needs is the sum of every layer's last texture + one scratch texture (the biggest layer with 3 or more passes). In preview, while that is over the budget the
//     biggest layer's pass size is lowered by a quarter (logged: degraded=1 in the layer's M line, InfoMpDegraded). Never an effect dropped, never a failure. In export nothing is reduced; it is logged (InfoMpOverBudget).
//   * Free pool textures that do not fit are freed oldest first (TrimPool) before a new one is made.
//
// Static result cache and governor:
//   (1) What the passes BEFORE the last one of a layer made (the pool texture the last pass reads) is KEPT between frames while nothing it depends on has changed. The key is a 64 bit hash of: the picture's identity
//       (DrawCmd::SrcId: decoder picture = wrapper + fence value, still image = wrapper, SR_AddLayerReuse = the slot's last upload; text = a hash of its vertices + shadow key + glyph atlas version), its layout, the pass
//       size and room, the alpha mode and the aspect, and for every effect of those passes: its id, whether it made it into its pipeline, its parameters, its mask header (+ the shared mask points), the pipeline pointer,
//       SRRenderer::EffectEpoch (any effect source registered anew); and the time (FxTime) only when one of those effects is animated. A HIT draws NO texture pass: a still image, a paused clip, a text that does not
//       move, or a layer whose animation only touches its last pass costs zero texture passes. A MISS runs the passes and keeps the result (one texture per slot; the old one is released first, so it can serve as scratch).
//       Never kept: an export, a plan with a Gaussian Blur node among the texture passes (a blur's textures live for one frame only), a pass that is still compiling or was skipped, a picture of unknown identity
//       (a D3D11 zero copy texture is rewritten in place), a slot used by two draws in the same render. Entries unused for 180 renders are released; when the pool budget needs the memory the idle ones go first.
//       SPARKYEDIT_FX_CACHE = on (default) | still (no decoder pictures) | off. The effect report has a "K" line per layer ("K draw=3 cache=hit saved=2 why=").
//   (2) The governor (GovernorFeed, fed by GpuPoll): the smoothed effect GPU time of the measured frames over SPARKYEDIT_FX_BUDGET_MS (default 8) for 30 frames lowers the pass resolution one step (x1.0, x0.75, x0.5 of the
//       SPARKYEDIT_FX_QUALITY size, never below 0.25); a step comes back after 120 frames in which the bigger size is predicted to fit (cost follows the area). Logged (report line "G"), preview only; an export is never
//       touched and its frames are not counted. SPARKYEDIT_FX_GOVERNOR=0 turns it off.
//
// Transitions: a layer inside a shader transition (SR_SetLastDrawTransition) runs its effects FIRST and the transition LAST.
//   * The planner ends such a plan with a transition pass (plan text "T", PlanPass::IsTransition). Every effect pass writes a texture; the transition is the pass the canvas pass draws, with its own pipeline
//     (SRRenderer::GetTransitionMpPso): the layer's quad, the transition's shader, Fetch = the last texture (Shaders/LayerShaders.h kPSTransitionMpFetch). The screen position the transition needs (SV_POSITION and
//     its derivatives) is the canvas pixel of the final draw, so the transition math is unchanged. An effect sees the clip as it is before the transition touches it, like in most editors.
//   * A layer whose chain has no usable effect has no plan: it is drawn by the usual transition code.
//
// Gaussian Blur: a pass NODE at its real position (host pass, plan text "B<id>"). It reads the picture before it (the layer's own picture when it comes first, else the texture of the pass before, or the result of
//   another blur) and writes the blurred picture into its own reduced RGBA16F texture (SRRenderer::RunHostBlurPass, Frame/GaussianBlur.cpp). It covers the SAME extent as its input (picture + the same room), so the
//   next pass reads it exactly like a pass texture (g_TexA, Mode.x = -1, Trans.xy = the room of the input). A chain that ENDS with a blur has an empty last pass ("present"): the canvas pass draws the blur's result
//   with the plain layer pipeline, no effect shader. Its textures live in SRRenderer::HostBlurWorks (not in the pool) and count in the budget estimate.
//
// Each pass uploads only ITS OWN effects' parameters and masks (slots 0 .. m of the constant buffer); the pass keeps the chain index of every effect.
// Pool: textures are handed out by size. A scratch texture goes back to the pool as soon as the next pass has read it; the texture the last pass reads stays taken until the end of the frame.
#include "Internal/RendererContext.h"

#include <algorithm>
#include <cctype>
#include <cmath>
#include <cstdlib>
#include <cstring>
#include <string>

namespace
{
    // What a pass of the plan needs from the layer's own picture
    struct LayerSource
    {
        IShaderResourceBinding* Srb = nullptr;
        int                     W = 0, H = 0; // the picture's own size
        float                   Layout = 0.f, Hd = 0.f;
    };

    // One layer that will be drawn as passes this frame (found by phase 1, sized by phase 2, drawn by phase 3)
    struct Cand
    {
        size_t     Di = 0;
        PassPlan   Plan;
        LayerSource Src;
        int        W = 0, H = 0; // pass size (Stage 4: the size of the picture PLUS its room)
        int        CapW = 0, CapH = 0; // the most the pass size may be: the padded picture's own size (preview: at most 4096)
        int        FullW = 0, FullH = 0; // the padded picture's own size (picture + room, no cap): what "the picture's own size" means for the pass textures
        float      PadX = 0.f, PadY = 0.f; // the layer's room per side (picture widths / heights), 0 when no pad effect asks for any
        bool       Degraded = false;
        bool       Depth = false; // Stage 5: a picture of the 3D scene / the scene view: the last pass is drawn with the depth tested pipeline
        int        TexPasses() const { return Plan.Passes.empty() ? 0 : (int)Plan.Passes.size() - 1; }
        int        PoolPasses() const // texture passes that write a POOL texture (a Gaussian Blur node has textures of its own, see HostBytes)
        {
            int n = 0;
            for (size_t i = 0; i + 1 < Plan.Passes.size(); ++i)
                n += (Plan.Passes[i].IsHost || Plan.Passes[i].IsMulti) ? 0 : 1; // blur and multi pass nodes have textures of their own
            return n;
        }
        uint64_t   Bytes() const { return PoolPasses() > 0 ? (uint64_t)W * (uint64_t)H * 8ull : 0ull; } // a one pass layer (a padded picture drawn straight from its source) holds no texture
    };

    constexpr int kMinPassDim = 64;   // never a pass texture smaller than this (or the source, when that is smaller)
    constexpr int kMaxPassDim = 4096; // preview cap (export = the source's own size)
    constexpr int kBucket     = 64;
    constexpr int kMaxExportDim = 16384; // export: the padded picture's own size, but never above what a texture can be
    constexpr int kPadFloat   = 7;       // floats 7, 8 of a pad effect's values = the room per side (keep in step with MotionBlurMotion.PadFloat in C#)
    constexpr float kMaxRoom  = 2.f;     // keep in step with EffectReach.MaxPad in C#

    // target pixels -> pass dimension: clamped to [min(64, cap), cap], rounded up to a multiple of 64, and kept at the last frame's value unless it grew or shrank by >= 2 buckets
    int BucketDim(int target, int prev, int cap)
    {
        cap          = std::max(cap, 1);
        const int lo = std::min(kMinPassDim, cap);
        target       = std::min(std::max(target, lo), cap);
        const int up = std::min(((target + kBucket - 1) / kBucket) * kBucket, cap);
        if (prev > 0 && prev <= cap && up <= prev && prev - up < 2 * kBucket)
            return prev;
        return up;
    }

    // The two edges of the layer's quad in canvas pixels (the picture's width and height as they appear on the canvas). False when the quad reaches behind the camera (no usable size).
    bool ProjectedEdges(const Mat4& mvp, int canvasW, int canvasH, float& w, float& h)
    {
        const float lx[4] = {-0.5f, 0.5f, 0.5f, -0.5f}; // top left, top right, bottom right, bottom left (the unit quad of kVS, see Shaders/LayerShaders.h)
        const float ly[4] = {0.5f, 0.5f, -0.5f, -0.5f};
        float       px[4], py[4];
        for (int k = 0; k < 4; ++k)
        {
            const float cx = lx[k] * mvp.m[0] + ly[k] * mvp.m[4] + mvp.m[12];
            const float cy = lx[k] * mvp.m[1] + ly[k] * mvp.m[5] + mvp.m[13];
            const float cw = lx[k] * mvp.m[3] + ly[k] * mvp.m[7] + mvp.m[15];
            if (!(cw > 1e-4f))
                return false;
            px[k] = cx / cw * 0.5f * (float)canvasW;
            py[k] = cy / cw * 0.5f * (float)canvasH;
        }
        w = std::hypot(px[1] - px[0], py[1] - py[0]);
        h = std::hypot(px[3] - px[0], py[3] - py[0]);
        return std::isfinite(w) && std::isfinite(h);
    }

    // Stage 6: about how much memory the textures of one Gaussian Blur node need at a pass size of w x h (the budget estimate; the real textures are made by BlurPicture): the two ping pong textures of level k,
    // plus the levels in between when the radius needs two or more reductions
    uint64_t HostBlurEstimate(float radiusPct, int w, int h, float padX)
    {
        if (!std::isfinite(radiusPct) || !(radiusPct > 0.001f))
            return 0ull;
        const float pictureW = (float)w / (1.f + 2.f * padX);
        const int   k        = BlurLevelsFor(radiusPct * 0.01f * pictureW);
        const int   lw       = std::max(1, (w + (1 << k) - 1) >> k);
        const int   lh       = std::max(1, (h + (1 << k) - 1) >> k);
        uint64_t    px       = 2ull * (uint64_t)lw * (uint64_t)lh;
        if (k >= 2)
            px += (uint64_t)w * (uint64_t)h / 3ull;
        return px * 8ull;
    }

    float ReadEnvFloat(const char* name, float fallback)
    {
        char  buf[32] = {};
        DWORD n       = GetEnvironmentVariableA(name, buf, (DWORD)sizeof(buf));
        if (n == 0 || n >= sizeof(buf))
            return fallback;
        char*       end = nullptr;
        const float v   = std::strtof(buf, &end);
        return end != buf && std::isfinite(v) ? v : fallback;
    }

    // Stage 9: FNV-1a over bytes (the cache key, the text picture's identity)
    struct Fnv
    {
        uint64_t h = 1469598103934665603ull;
        void     Bytes(const void* p, size_t n)
        {
            const unsigned char* b = static_cast<const unsigned char*>(p);
            for (size_t i = 0; i < n; ++i)
            {
                h ^= b[i];
                h *= 1099511628211ull;
            }
        }
        template <class T>
        void Pod(const T& v)
        {
            Bytes(&v, sizeof(T));
        }
    };

    constexpr uint64_t kFxCacheKeepRuns = 180; // a kept result nobody asked for in this many renders is released
    constexpr int      kGovOverFrames   = 30;  // measured frames over the budget before the resolution goes down one step
    constexpr int      kGovUnderFrames  = 120; // measured frames with room before it goes up one step
    constexpr int      kGovMaxLevel     = 2;   // x1.0, x0.75, x0.5

    // The identity of a text layer's picture: what the pre render draws into the slot's text target (the vertices of the layer, its shadow, the glyph atlas version). 0 = cannot tell.
    uint64_t TextSourceId(const DrawCmd& d, const std::vector<TextVertex>& verts, uint64_t atlasVer)
    {
        Fnv f;
        f.Pod(d.TextWidth);
        f.Pod(d.TextHeight);
        f.Pod(d.TextVertexCount);
        f.Pod(d.ShadowKey);
        f.Pod(d.ShadowVertexCount);
        f.Pod(d.ShadowBlur);
        f.Pod(d.ShadowSpread);
        f.Pod(d.ShadowScale);
        f.Pod(atlasVer);
        if (d.TextVertexCount > 0)
        {
            if ((size_t)d.TextFirstVertex + (size_t)d.TextVertexCount > verts.size())
                return 0;
            f.Bytes(verts.data() + d.TextFirstVertex, (size_t)d.TextVertexCount * sizeof(TextVertex));
        }
        return f.h | 1ull;
    }
} // namespace

FxClass SRRenderer::FxClassOf(int id) const
{
    FxClass c;
    auto    it = ShaderEffects.find(id);
    if (it == ShaderEffects.end())
        return c;
    c.Known        = true;
    c.Failed       = it->second.Failed;
    c.SamplesInput = it->second.SamplesInput;
    c.UsesPad      = it->second.UsesPad;
    c.Animated     = it->second.Animated;
    c.IsHostPass   = it->second.GpuGaussian;
    c.SubPasses    = it->second.MultiPass ? (int)it->second.Passes.size() : 0; // Stage 06: a multi pass effect is a node of the chain (Frame/MultiPass.cpp)
    return c;
}

// SPARKYEDIT_FX_QUALITY (preview only, 0.25 .. 1.0, default 1.0). Read once.
float SRRenderer::FxQualityNow()
{
    if (FxQuality < 0.f)
    {
        FxQuality = std::min(1.f, std::max(0.25f, ReadEnvFloat("SPARKYEDIT_FX_QUALITY", 1.f)));
        char msg[96];
        std::snprintf(msg, sizeof(msg), "SceneRenderer: SPARKYEDIT_FX_QUALITY=%.2f\n", FxQuality);
        OutputDebugStringA(msg);
    }
    return FxQuality;
}

// SPARKYEDIT_FX_POOL_MB (default 1536, 64 .. 16384). Read once.
uint64_t SRRenderer::FxPoolBudgetBytes()
{
    if (FxPoolMB < 0)
    {
        FxPoolMB = (int)std::min(16384.f, std::max(64.f, ReadEnvFloat("SPARKYEDIT_FX_POOL_MB", 1536.f)));
        char msg[96];
        std::snprintf(msg, sizeof(msg), "SceneRenderer: SPARKYEDIT_FX_POOL_MB=%d\n", FxPoolMB);
        OutputDebugStringA(msg);
    }
    return (uint64_t)FxPoolMB * 1024ull * 1024ull;
}

uint64_t SRRenderer::PoolBytes() const
{
    uint64_t b = 0;
    for (const PoolTex& p : TexPool)
        b += p.Bytes();
    return b;
}

// Frees the oldest FREE pool textures until PoolBytes() + wantBytes fits the budget. A free texture of size keepW x keepH is freed last (the caller is about to reuse that size).
void SRRenderer::TrimPool(uint64_t wantBytes, int keepW, int keepH)
{
    const uint64_t budget = FxPoolBudgetBytes();
    for (int round = 0; round < 2; ++round)
    {
        while (PoolBytes() + wantBytes > budget)
        {
            int      victim = -1;
            uint64_t oldest = ~0ull;
            for (size_t i = 0; i < TexPool.size(); ++i)
            {
                const PoolTex& p = TexPool[i];
                if (!p.Tex || p.Busy)
                    continue;
                if (round == 0 && p.W == keepW && p.H == keepH)
                    continue;
                if (p.LastFrame < oldest)
                {
                    oldest = p.LastFrame;
                    victim = (int)i;
                }
            }
            if (victim < 0)
                break;
            TexPool[(size_t)victim] = PoolTex{};
        }
    }
}

// A pool texture of exactly w x h (RGBA16F, render target + shader resource), marked Busy. A free entry of the same size is reused; else a free entry of another size is made again at this size;
// else a new entry is added. -1 when the texture could not be created.
int SRRenderer::AcquirePoolTex(int w, int h)
{
    if (w <= 0 || h <= 0 || !Device)
        return -1;

    int pick = -1;
    for (size_t i = 0; i < TexPool.size(); ++i)
    {
        if (!TexPool[i].Busy && TexPool[i].Tex && TexPool[i].W == w && TexPool[i].H == h)
        {
            pick = (int)i;
            break;
        }
    }
    if (pick < 0)
    {
        for (size_t i = 0; i < TexPool.size(); ++i)
        {
            if (!TexPool[i].Busy)
            {
                pick = (int)i;
                break;
            }
        }
    }
    if (pick < 0)
    {
        TexPool.emplace_back();
        pick = (int)TexPool.size() - 1;
    }

    PoolTex& p = TexPool[(size_t)pick];
    if (!p.Tex || p.W != w || p.H != h)
    {
        p.Tex.Release();
        p.W = p.H = 0;
        TrimPool((uint64_t)w * (uint64_t)h * 8ull, w, h); // make room first: the oldest free textures of other sizes go
        p.Srbs.clear();
        p.W = p.H = 0;

        TextureDesc td;
        td.Name              = "Sparky effect pass";
        td.Type              = RESOURCE_DIM_TEX_2D;
        td.Width             = (Uint32)w;
        td.Height            = (Uint32)h;
        td.MipLevels         = 1;
        td.Format            = TEX_FORMAT_RGBA16_FLOAT;
        td.BindFlags         = BIND_SHADER_RESOURCE | BIND_RENDER_TARGET;
        td.Usage             = USAGE_DEFAULT;
        td.ClearValue.Format = td.Format;
        Device->CreateTexture(td, nullptr, &p.Tex);
        if (!p.Tex)
            return -1;
        p.W = w;
        p.H = h;
    }
    p.Busy      = true;
    p.LastFrame = FrameId;
    return pick;
}

// What a layer's pass reads: g_TexA = the pool texture, Constants = the slot's own buffer (the pass writes its constants there, like every layer). One binding per buffer the texture was used with.
IShaderResourceBinding* SRRenderer::PoolSrb(int index, Slot& s)
{
    return PoolSrbCb(index, s.Cb.RawPtr());
}

// The same for any constant buffer (Stage 5: the adjustment layers' AdjCb and the isolated objects' IsoCb).
IShaderResourceBinding* SRRenderer::PoolSrbCb(int index, IBuffer* cbuf)
{
    if (index < 0 || index >= (int)TexPool.size() || !cbuf || !Pso || !Dummy)
        return nullptr;
    PoolTex& p = TexPool[(size_t)index];
    if (!p.Tex)
        return nullptr;
    for (PoolTex::SrbEntry& e : p.Srbs)
    {
        if (e.Cb.RawPtr() == cbuf && e.Srb)
            return e.Srb.RawPtr();
    }

    if (p.Srbs.size() >= 16)
        p.Srbs.erase(p.Srbs.begin()); // bindings of buffers that are gone (a slot that was made again) must not pile up
    PoolTex::SrbEntry e;
    CreateLayerSrb(Pso.RawPtr(), e.Srb);
    if (!e.Srb)
        return nullptr;
    ITextureView* dummy = Dummy->GetDefaultView(TEXTURE_VIEW_SHADER_RESOURCE);
    auto bind = [&](SHADER_TYPE stage, const char* name, IDeviceObject* obj) {
        if (IShaderResourceVariable* v = e.Srb->GetVariableByName(stage, name))
            v->Set(obj);
    };
    bind(SHADER_TYPE_PIXEL, "g_TexA", p.Tex->GetDefaultView(TEXTURE_VIEW_SHADER_RESOURCE));
    bind(SHADER_TYPE_PIXEL, "g_TexB", dummy);
    bind(SHADER_TYPE_PIXEL, "g_TexC", dummy);
    bind(SHADER_TYPE_VERTEX, "Constants", cbuf);
    bind(SHADER_TYPE_PIXEL, "Constants", cbuf);
    e.Cb = cbuf;
    p.Srbs.push_back(std::move(e));
    return p.Srbs.back().Srb.RawPtr();
}

// ================= Stage 9: the static result cache =================
// SPARKYEDIT_FX_CACHE: "off" / "0" / "no" = nothing is kept; "still" = only pictures that cannot change under us are kept (still images, text, SR_AddLayerReuse), no decoder pictures; anything else (default) = on. Read once.
int SRRenderer::FxCacheModeNow()
{
    if (FxCacheMode >= 0)
        return FxCacheMode;
    FxCacheMode = 2;
    char  buf[32] = {};
    DWORD n       = GetEnvironmentVariableA("SPARKYEDIT_FX_CACHE", buf, (DWORD)sizeof(buf));
    if (n > 0 && n < sizeof(buf))
    {
        std::string v = buf;
        for (char& c : v)
            c = (char)std::tolower((unsigned char)c);
        if (v == "off" || v == "0" || v == "no")
            FxCacheMode = 0;
        else if (v == "still" || v == "stills")
            FxCacheMode = 1;
    }
    OutputDebugStringA(FxCacheMode == 2 ? "SceneRenderer: SPARKYEDIT_FX_CACHE=on (static result cache, stage 9)\n" : (FxCacheMode == 1 ? "SceneRenderer: SPARKYEDIT_FX_CACHE=still (no decoder pictures)\n" : "SceneRenderer: SPARKYEDIT_FX_CACHE=off\n"));
    return FxCacheMode;
}

// The slot lets go of its kept texture: it is a free pool texture again (usable as scratch in this very frame).
void SRRenderer::UnpinCache(int slot)
{
    if (slot < 0 || slot >= (int)FxCache.size())
        return;
    FxCacheEntry& e = FxCache[(size_t)slot];
    if (e.Pool >= 0 && e.Pool < (int)TexPool.size() && TexPool[(size_t)e.Pool].CacheSlot == slot)
    {
        TexPool[(size_t)e.Pool].CacheSlot = -1;
        TexPool[(size_t)e.Pool].Busy      = false;
    }
    e = FxCacheEntry{};
}

void SRRenderer::UnpinAllCaches()
{
    for (size_t i = 0; i < FxCache.size(); ++i)
        UnpinCache((int)i);
    for (PoolTex& p : TexPool) // a pinned texture whose entry is gone: never leave one Busy for good
    {
        if (p.CacheSlot >= 0)
        {
            p.CacheSlot = -1;
            p.Busy      = false;
        }
    }
}

// ================= Stage 9: the preview governor =================
bool SRRenderer::GovernorOn()
{
    if (GovEnv < 0)
    {
        GovEnv = 1;
        char  buf[32] = {};
        DWORD n       = GetEnvironmentVariableA("SPARKYEDIT_FX_GOVERNOR", buf, (DWORD)sizeof(buf));
        if (n > 0 && n < sizeof(buf))
        {
            std::string v = buf;
            for (char& c : v)
                c = (char)std::tolower((unsigned char)c);
            if (v == "0" || v == "off" || v == "no")
                GovEnv = 0;
        }
        OutputDebugStringA(GovEnv == 1 ? "SceneRenderer: SPARKYEDIT_FX_GOVERNOR=on (preview resolution follows the effect GPU time, stage 9)\n" : "SceneRenderer: SPARKYEDIT_FX_GOVERNOR=off\n");
    }
    return GovEnv == 1;
}

// SPARKYEDIT_FX_BUDGET_MS: the effect GPU time per frame the governor aims for (default 8, 1 .. 100). Read once.
float SRRenderer::GovernorBudgetMs()
{
    if (GovBudgetMs < 0.f)
    {
        GovBudgetMs = std::min(100.f, std::max(1.f, ReadEnvFloat("SPARKYEDIT_FX_BUDGET_MS", 8.f)));
        char msg[96];
        std::snprintf(msg, sizeof(msg), "SceneRenderer: SPARKYEDIT_FX_BUDGET_MS=%.1f\n", GovBudgetMs);
        OutputDebugStringA(msg);
    }
    return GovBudgetMs;
}

float SRRenderer::GovernorScale() const
{
    return GovLevel <= 0 ? 1.f : (GovLevel == 1 ? 0.75f : 0.5f);
}

// What the pass size policy multiplies the layer's size on the canvas with. Export: 1. Preview: SPARKYEDIT_FX_QUALITY x the governor's step, never below 0.25.
float SRRenderer::FxQualityEffective()
{
    if (FinalQuality)
        return 1.f;
    const float base = FxQualityNow();
    return GovernorOn() ? std::max(0.25f, base * GovernorScale()) : base;
}

// One measured frame (GpuPoll, a few frames after it was drawn): effectMs = GPU time of the multi pass textures + the effect layers' own draws.
// An export frame resets the window (its timing says nothing about the preview). After a change the next frames are ignored: they were recorded before the change.
void SRRenderer::GovernorFeed(double effectMs, bool finalFrame)
{
    if (!GovernorOn() || !std::isfinite(effectMs))
        return;
    if (finalFrame)
    {
        GovOver = GovUnder = 0;
        GovHaveAvg = false;
        GovSettle  = kGpuRing + 4;
        return;
    }
    if (GovSettle > 0)
    {
        --GovSettle;
        return;
    }
    GovAvgMs   = GovHaveAvg ? GovAvgMs * 0.8 + effectMs * 0.2 : effectMs;
    GovHaveAvg = true;

    const double budget = (double)GovernorBudgetMs();
    // would the next bigger step still fit? the cost of a pass follows its area
    const float  curScale  = GovernorScale();
    const float  nextScale = GovLevel > 0 ? (GovLevel == 1 ? 1.f : 0.75f) : 1.f;
    const double predicted = GovAvgMs * (double)((nextScale * nextScale) / (curScale * curScale));

    auto note = [&](const char* why) {
        char line[240];
        std::snprintf(line, sizeof(line), "G level=%d scale=%.2f ms=%.2f budget=%.1f why=%s", GovLevel, GovernorScale(), GovAvgMs, budget, why);
        if (PsoEvents.size() < 256)
            PsoEvents.emplace_back(line);
        OutputDebugStringA((std::string("SceneRenderer: governor ") + line + "\n").c_str());
    };

    if (GovAvgMs > budget)
    {
        GovUnder = 0;
        if (GovLevel < kGovMaxLevel)
        {
            if (++GovOver >= kGovOverFrames)
            {
                ++GovLevel;
                ++GovChanges;
                GovOver   = 0;
                GovSettle = kGpuRing + 4;
                GovHaveAvg = false; // the next average is measured at the new size
                note("effects_over_budget");
            }
        }
        else
            GovOver = 0; // already at the lowest step
    }
    else if (GovLevel > 0 && predicted < budget * 0.8)
    {
        GovOver = 0;
        if (++GovUnder >= kGovUnderFrames)
        {
            --GovLevel;
            ++GovChanges;
            GovUnder   = 0;
            GovSettle  = kGpuRing + 4;
            GovHaveAvg = false;
            note("headroom");
        }
    }
    else
    {
        GovOver  = 0;
        GovUnder = 0;
    }
}

// Diagnostics: SPARKYEDIT_FX_PASSES=0 switches the whole pass renderer off (layers with 2+ passes are drawn plain, no pass texture is made). For bisecting a crash only.
static bool FxPassesEnabled()
{
    static const bool on = GetEnvInt("SPARKYEDIT_FX_PASSES", 1) != 0;
    return on;
}

// Diagnostics: the crash log's "stage" says how far the frame got. A formatted stage lives in a thread local buffer (g_stage is only a pointer).
static void FxStagef(const char* fmt, size_t a, long b, size_t c)
{
    static thread_local char buf[160];
    std::snprintf(buf, sizeof(buf), fmt, a, b, c);
    g_stage = buf;
}

void SRRenderer::PrepareChainPasses()
{
    struct StageRestore
    {
        const char* Prev = g_stage;
        ~StageRestore() { g_stage = Prev; }
    } stageRestore;
    g_stage = "PassExec: start";
    TrimHostBlurs();  // Stage 6: with last frame's count
    HostBlurUsed = 0; // the blur nodes of this frame take their works from the start again
    TrimMultiWorks(); // Stage 06: the same for the multi pass effect nodes
    MultiUsed = 0;
    MpOfDraw.assign(Draws.size(), MpDraw{});
    MpLayerCount = MpTexPasses = MpPixels = MpPoolKB = 0;
    MpScaled = MpDegradedCount = MpOverBudget = MpPadded = 0;
    MpCacheHits = MpCacheMisses = MpCacheSaved = MpCacheKB = 0;
    ++PassRunId;
    for (PoolTex& p : TexPool)
        p.Busy = p.CacheSlot >= 0; // every texture of the last frame is free again (its canvas pass has been recorded), except the ones the static result cache keeps (Stage 9)

    if (!Device || !Ctx || !Pso || !Dummy || ShaderEffects.empty())
        return;
    if (!FxPassesEnabled())
        return; // SPARKYEDIT_FX_PASSES=0

    g_stage = "PassExec: cache housekeeping";
    // ---- Stage 9: the cache. An export starts with nothing kept (its frames are all new and the memory is needed at full size); entries nobody asked for in a while are released.
    if (FinalQuality || FxCacheModeNow() == 0)
        UnpinAllCaches();
    else
    {
        for (size_t i = 0; i < FxCache.size(); ++i)
        {
            if (FxCache[i].Valid && PassRunId > FxCache[i].LastUsed + kFxCacheKeepRuns)
                UnpinCache((int)i);
        }
    }

    const float    quality = FxQualityEffective(); // Stage 9: 1 in an export, else SPARKYEDIT_FX_QUALITY x the governor's step
    const uint64_t budget  = FxPoolBudgetBytes();
    MpBudgetKB             = budget / 1024ull;
    if (MpSizeMem.size() < Slots.size())
        MpSizeMem.resize(Slots.size());

    // ================= PHASE 1: which layers are drawn as passes, what their pictures are, and how big their pass textures should be
    g_stage = "PassExec: phase 1 (plans)";
    std::vector<Cand> cands;
    for (size_t di = 0; di < Draws.size(); ++di)
    {
        const DrawCmd& d = Draws[di];
        if (d.IsAdjust || d.Mesh >= 0 || d.FxCount <= 0 || d.Slot < 0 || d.Slot >= (int)Slots.size())
            continue; // adjustment layers, meshes and isolated 3D objects: handled by Frame/InlinePasses.cpp
        MpDraw& mp      = MpOfDraw[di];
        mp.Considered   = true;

        // ---- the plan
        PlanInput pin;
        pin.FxIds        = d.FxIds;
        pin.Count        = std::min(d.FxCount, (int)kMaxFx);
        pin.Source       = d.IsText ? PlanSource::Text : PlanSource::Flat;
        // Stage 5: a picture of the 3D scene / the scene view (depthQuad, exactly as the canvas pass decides it) takes no transition (it is drawn plain), so it does not wait for stage 7
        const bool depthQuad = (d.Depth || ViewActive) && PsoDepth;
        pin.InTransition = d.TransEffect > 0 && !depthQuad;
        pin.DepthOrView  = d.Depth || ViewActive;
        pin.DepthGrid    = GridWanted(d); // Stage 10: a depth mesh: the effects run on the flat picture first, the grid is drawn from the last texture
        PassPlan plan    = PlanChain(pin, [this](int id) { return FxClassOf(id); });
        mp.Passes        = (int)plan.Passes.size();
        if (plan.Passes.empty())
            continue; // nothing usable in the chain: the layer is drawn plain by the usual code
        // ---- Stage 4: the room around the picture. The scene builder drew the layer's quad that much bigger (d.Model is the padded quad) and wrote the same room into the floats 7, 8 of every effect that carries
        // sparky:pad. Every pass texture covers the picture plus that room, and the pad effects see e.uv in picture units (the host maps it, see kPSEffectMpFetch).
        float padX = 0.f, padY = 0.f;
        for (int e = 0; e < pin.Count; ++e)
        {
            const FxClass fc = FxClassOf(d.FxIds[e]);
            if (!fc.Known || fc.Failed || !fc.UsesPad)
                continue;
            const float x = d.FxParams[e][kPadFloat], y = d.FxParams[e][kPadFloat + 1];
            padX          = std::max(padX, std::isfinite(x) ? std::min(std::max(x, 0.f), kMaxRoom) : 0.f);
            padY          = std::max(padY, std::isfinite(y) ? std::min(std::max(y, 0.f), kMaxRoom) : 0.f);
        }
        const bool padded = padX > 0.f || padY > 0.f;

        // A layer whose passes cannot run: drawn without its effects, or (with room around the picture: drawn plain it would be stretched over the bigger quad) not drawn this frame. Always with the reason.
        auto plain = [&](const std::string& why) {
            mp.WhyPlain = why;
            if (padded)
                mp.Hold = true;
        };

        if (plan.Passes.size() < 2 && !padded)
        {
            mp.OnePass = true; // that one pass is drawn straight onto the canvas (GetOnePassPso)
            continue;
        }

        // ---- the layer's own picture (pass 0 reads it)
        Slot&       s = Slots[d.Slot];
        LayerSource src;
        if (d.IsText)
        {
            if (!s.TextSrb || !s.TextRT)
            {
                plain("the text layer has no picture yet");
                continue;
            }
            src.Srb    = s.TextSrb.RawPtr();
            src.W      = s.TextRtW;
            src.H      = s.TextRtH;
            src.Layout = -1.f; // premultiplied text target
        }
        else if (d.Srb)
        {
            for (const ExtTex& e : s.Ext)
            {
                if (e.Srb.RawPtr() == d.Srb && e.Tex)
                {
                    const TextureDesc& td = e.Tex->GetDesc();
                    src.W                 = (int)td.Width;
                    src.H                 = (int)td.Height;
                    break;
                }
            }
            src.Srb    = d.Srb;
            src.Layout = (float)SR_BGRA; // zero copy pictures are always RGB
        }
        else
        {
            if (!s.Srb || !s.TexA)
            {
                plain("the layer has no picture yet");
                continue;
            }
            src.Srb    = s.Srb.RawPtr();
            src.W      = s.Width;
            src.H      = s.Height;
            src.Layout = (float)s.Layout;
            src.Hd     = s.Hd ? 1.f : 0.f;
        }
        if (src.W <= 0 || src.H <= 0)
        {
            // the size of a zero copy picture was not found among the slot's textures: any size does (the layer is drawn from the texture with bilinear filtering), take the canvas'
            src.W = CanvasW > 0 ? CanvasW : RtW;
            src.H = CanvasH > 0 ? CanvasH : RtH;
        }
        if (!src.Srb || !s.Cb || src.W <= 0 || src.H <= 0)
        {
            plain("the layer's picture is not available");
            continue;
        }

        // ---- the size of the pass textures (Stage 3). Export: the source's own size. Preview: the layer's size on the canvas x quality, never above the source, at most 4096.
        Cand c;
        c.Di   = di;
        c.Plan = std::move(plan);
        c.Src  = src;
        c.PadX = padX;
        c.PadY = padY;
        c.Depth = depthQuad;
        // the padded picture's own size: the picture plus its room on both sides (Stage 4). Without room this is the picture's own size, as in Stage 3.
        const int padW = std::max(1, (int)std::ceil((double)src.W * (1.0 + 2.0 * (double)padX)));
        const int padH = std::max(1, (int)std::ceil((double)src.H * (1.0 + 2.0 * (double)padY)));
        c.W    = FinalQuality ? std::min(padW, kMaxExportDim) : padW;
        c.H    = FinalQuality ? std::min(padH, kMaxExportDim) : padH;
        c.CapW  = c.W;
        c.CapH  = c.H;
        c.FullW = padW;
        c.FullH = padH;
        if (!FinalQuality)
        {
            const int capW = std::min(padW, kMaxPassDim), capH = std::min(padH, kMaxPassDim);
            c.CapW = capW;
            c.CapH = capH;
            MpSizeMemory& mem = MpSizeMem[(size_t)d.Slot];
            // the same camera the canvas pass uses for this layer: the scene view's free camera, else the flat one (a picture of the 3D scene has the same x / y / w as a flat layer, only its depth differs)
            const Mat4 mvp    = ViewActive ? Mul(d.Model, ViewProj) : Mul(d.Model, Scale(1.f / (kCanvasWorldHeight * 0.5f * ((float)CanvasW / (float)CanvasH)), 1.f / (kCanvasWorldHeight * 0.5f), 0.f));
            float pw = 0.f, ph = 0.f;
            if (ProjectedEdges(mvp, CanvasW, CanvasH, pw, ph))
            {
                c.W = BucketDim((int)std::ceil(pw * quality), mem.W, capW);
                c.H = BucketDim((int)std::ceil(ph * quality), mem.H, capH);
            }
            else
            {
                c.W = capW; // the quad reaches behind the camera: no usable on screen size, the (capped) picture size
                c.H = capH;
            }
        }
        cands.push_back(std::move(c));
    }

    g_stage = "PassExec: phase 2 (budget)";
    // ================= PHASE 2: the memory budget. What a frame needs at once: the LAST texture of every layer (it stays until the canvas pass) + one scratch texture (the biggest layer with 3 or more passes).
    // Stage 6: the textures of the Gaussian Blur nodes of a layer (estimate at the layer's current pass size)
    auto hostBytes = [&](const Cand& c) {
        uint64_t b = 0;
        const DrawCmd& dc = Draws[c.Di];
        for (const PlanPass& pp : c.Plan.Passes)
        {
            if (pp.IsHost && !pp.Fx.empty())
                b += HostBlurEstimate(dc.FxParams[pp.Fx[0]][0], c.W, c.H, c.PadX);
            else if (pp.IsMulti && !pp.Fx.empty())
                b += MultiNodeEstimate(dc.FxIds[pp.Fx[0]], c.W, c.H); // Stage 06: the sub-pass textures of a multi pass effect
        }
        return b;
    };
    // Stage 9: kept results of slots that are NOT drawn as passes in this render (a layer cut away, scrubbed over ...) are idle memory: they count against the budget and go first (oldest first) when it is short.
    // The kept result of a layer that IS here is the same texture as its final one (counted once, below).
    std::vector<char> slotInCands(Slots.size(), 0);
    for (const Cand& c : cands)
        slotInCands[(size_t)Draws[c.Di].Slot] = 1;
    auto idleCacheBytes = [&]() {
        uint64_t b = 0;
        for (size_t i = 0; i < FxCache.size(); ++i)
        {
            const FxCacheEntry& e = FxCache[i];
            if (e.Valid && !(i < slotInCands.size() && slotInCands[i]) && e.Pool >= 0 && e.Pool < (int)TexPool.size())
                b += TexPool[(size_t)e.Pool].Bytes();
        }
        return b;
    };
    uint64_t idleCache = idleCacheBytes();
    auto need = [&]() {
        uint64_t finals = 0, scratch = 0;
        for (const Cand& c : cands)
        {
            finals += c.Bytes() + hostBytes(c);
            if (c.PoolPasses() >= 2)
                scratch = std::max(scratch, c.Bytes());
        }
        return finals + scratch + idleCache;
    };
    for (int guardIdle = 0; idleCache > 0 && need() > budget && guardIdle < 256; ++guardIdle)
    {
        int      victim = -1;
        uint64_t oldest = ~0ull;
        for (size_t i = 0; i < FxCache.size(); ++i)
        {
            const FxCacheEntry& e = FxCache[i];
            if (e.Valid && !(i < slotInCands.size() && slotInCands[i]) && e.LastUsed < oldest)
            {
                oldest = e.LastUsed;
                victim = (int)i;
            }
        }
        if (victim < 0)
            break;
        UnpinCache(victim);
        idleCache = idleCacheBytes();
    }
    if (!FinalQuality)
    {
        int guard = 0;
        while (need() > budget && guard++ < 512)
        {
            Cand* big = nullptr;
            for (Cand& c : cands)
            {
                const int loW = std::min(kMinPassDim, c.CapW), loH = std::min(kMinPassDim, c.CapH);
                if (c.TexPasses() > 0 && (c.W > loW || c.H > loH) && (!big || c.Bytes() + hostBytes(c) > big->Bytes() + hostBytes(*big)))
                    big = &c;
            }
            if (!big)
                break; // everything is already at the smallest size
            const int loW = std::min(kMinPassDim, big->CapW), loH = std::min(kMinPassDim, big->CapH);
            auto      shrink = [&](int v, int lo) {
                if (v <= lo)
                    return v;
                int nv = ((int)((float)v * 0.75f) / kBucket) * kBucket;
                if (nv >= v)
                    nv = v - kBucket;
                return std::max(nv, lo);
            };
            big->W        = shrink(big->W, loW);
            big->H        = shrink(big->H, loH);
            big->Degraded = true;
        }
    }
    if (need() > budget)
        MpOverBudget = 1; // export (nothing is reduced), or every layer is already at the smallest size
    if (!cands.empty())
    {
        static uint64_t s_lastDegraded = ~0ull;
        uint64_t        deg            = 0;
        for (const Cand& c : cands)
            deg += c.Degraded ? 1 : 0;
        if (deg != s_lastDegraded)
        {
            s_lastDegraded = deg;
            char msg[200];
            std::snprintf(msg, sizeof(msg), "SceneRenderer: effect pass pool: %d layer(s) as passes need %.1f MB of %.0f MB, %d layer(s) with a reduced pass size%s\n", (int)cands.size(),
                          (double)need() / 1048576.0, (double)budget / 1048576.0, (int)deg, MpOverBudget ? " (OVER BUDGET: not reduced)" : "");
            OutputDebugStringA(msg);
        }
    }
    for (const Cand& c : cands) // remember this frame's sizes (hysteresis of the next frame)
    {
        MpSizeMem[(size_t)Draws[c.Di].Slot].W = c.W;
        MpSizeMem[(size_t)Draws[c.Di].Slot].H = c.H;
    }

    // ================= PHASE 3: draw the passes before the last one of every layer into textures (shader passes: pool textures, Gaussian Blur nodes: their own reduced textures)
    for (Cand& c : cands)
    {
        const size_t   di   = c.Di;
        const DrawCmd& d    = Draws[di];
        MpDraw&        mp   = MpOfDraw[di];
        Slot&          s    = Slots[d.Slot];
        FxStagef("PassExec: phase 3, draw %zu, slot %ld, %zu passes (pipelines)", di, (long)d.Slot, c.Plan.Passes.size());
        const uint64_t wait0 = PsoWaitCount; // Stage 8: any answer "still compiling" of GetPassPso below moves it
        const PassPlan& plan = c.Plan;
        const LayerSource& src = c.Src;
        const int      W    = c.W;
        const int      H    = c.H;
        // A layer whose passes cannot run: drawn without its effects, or (with room around the picture: drawn plain it would be stretched over the bigger quad) not drawn this frame. Always with the reason.
        const bool roomy = c.PadX > 0.f || c.PadY > 0.f;
        auto plain = [&](const std::string& why) {
            mp.WhyPlain = why;
            if (roomy)
                mp.Hold = true;
        };
        // The layer cannot be drawn right without a pass that is still compiling (its quad has room only that pass fills): it is not drawn this frame. No slower shader stands in (it would be built
        // on the render thread: a hitch). The effect comes in a few frames, when the pipeline is ready.
        auto hold = [&]() {
            mp.Hold      = true;
            mp.Compiling = true;
            ++PsoHeldLayers;
        };

        // ---- the pipeline of the last pass first: when it cannot be built the layer is not worth any texture pass.
        // Stage 6: a chain that ENDS with a Gaussian Blur has an empty last pass ("present"): nothing to build, the canvas pass draws the blur's result with the plain layer pipeline.
        const bool     depthQuad = c.Depth; // Stage 5: a picture of the 3D scene / the scene view: depth tested last pass (the passes before it are flat, offscreen)
        const PlanPass& last     = plan.Passes.back();
        const bool     present   = last.IsPresent;
        // Stage 7: a layer inside a shader transition ends with the TRANSITION pass: it draws onto the canvas reading the texture the effects made. Its pipeline first: without it the layer is not worth any texture pass.
        const bool      transPass = last.IsTransition;
        IPipelineState* transPso  = nullptr;
        if (transPass)
        {
            std::string why;
            transPso = GetTransitionMpPso(d.TransEffect, &why);
            if (!transPso)
            {
                const size_t nl = why.find('\n');
                plain("the transition could not be built as the last pass (" + (nl == std::string::npos ? why : why.substr(0, nl)) + "): the layer is drawn through the plain transition without its effects");
                continue;
            }
        }
        std::vector<int> lastIds;
        for (int fx : last.Fx)
            lastIds.push_back(d.FxIds[fx]);
        FxMask          lastKept;
        IPipelineState* lastPso = (present || transPass) ? nullptr : GetPassPso(lastIds.data(), (int)lastIds.size(), depthQuad ? 2 : 1, &lastKept);

        // ---- the passes before it, into textures
        IShaderResourceBinding* inSrb    = src.Srb;
        float                   inLayout = src.Layout, inHd = src.Hd;
        int                     inPool   = -1;   // pool texture the next pass reads (-1: the layer's own picture, or a blur node's result)
        bool                    failed   = false;
        const char*             failWhy  = "an effect pass texture could not be created";
        // Stage 6: the picture the next pass reads, as the blur nodes need to know it: its size (the part of the pass size it covers) and the room it holds around the picture (per side, in picture widths).
        // The layer's own picture has no room; a shader pass writes the whole padded size; a blur node keeps the extent of its input (its texture is only smaller).
        const bool              padded   = c.PadX > 0.f || c.PadY > 0.f;
        int                     curW     = padded ? std::max(1, (int)std::lround((double)W / (1.0 + 2.0 * (double)c.PadX))) : W; // the picture alone: the pad room is not part of the layer's own picture
        int                     curH     = padded ? std::max(1, (int)std::lround((double)H / (1.0 + 2.0 * (double)c.PadY))) : H;
        float                   inRoomX  = 0.f, inRoomY = 0.f;

        // ---- Stage 9: the pipelines of the passes before the last one, asked for ONCE here (the loop below and the cache key both use them).
        struct PassRes
        {
            IPipelineState* Pso = nullptr;
            FxMask          Kept;
            bool            Host = false;
        };
        std::vector<PassRes> res(plan.Passes.size() - 1);
        for (size_t pi = 0; pi + 1 < plan.Passes.size(); ++pi)
        {
            const PlanPass& pass = plan.Passes[pi];
            if (pass.IsHost || pass.IsMulti)
            {
                res[pi].Host = true; // a node (Gaussian Blur / multi pass effect): no pipeline of the usual kind
                continue;
            }
            std::vector<int> ids;
            for (int fx : pass.Fx)
                ids.push_back(d.FxIds[fx]);
            res[pi].Pso = GetPassPso(ids.data(), (int)ids.size(), 0, &res[pi].Kept);
        }

        FxStagef("PassExec: phase 3, draw %zu, slot %ld, %zu passes (cache)", di, (long)d.Slot, plan.Passes.size());
        // ---- Stage 9: is what the passes before the last one make worth keeping, and is the kept result still the right one?
        const int   slotIx    = d.Slot;
        bool        cacheable = false;
        bool        hit       = false;
        bool        dupSlot   = false; // the slot's kept texture belongs to ANOTHER draw of this very render: it must not be touched
        uint64_t    cacheKey  = 0;
        std::string cacheWhy;
        if (c.TexPasses() == 0)
            mp.CacheState = 0; // no texture pass: nothing to keep
        else if (FxCacheModeNow() == 0)
            cacheWhy = "SPARKYEDIT_FX_CACHE=off";
        else if (FinalQuality)
            cacheWhy = "export (every exported frame is new)";
        else
        {
            bool anyHost = false, anyMissing = false;
            for (const PassRes& pr : res)
            {
                anyHost |= pr.Host;
                if (!pr.Host && (!pr.Pso || pr.Kept.none()))
                    anyMissing = true;
            }
            uint64_t srcId = 0;
            if (!anyHost && !anyMissing)
                srcId = d.IsText ? TextSourceId(d, FrameTextVertices, TextAtlasVer) : d.SrcId;
            if (anyHost)
                cacheWhy = "a Gaussian Blur / multi pass effect node is among the texture passes (its textures are not kept)";
            else if (anyMissing)
                cacheWhy = "a texture pass is still compiling or did not build";
            else if (srcId == 0)
                cacheWhy = d.IsText ? "the text picture cannot be identified" : "the picture's identity is unknown (a zero copy texture the decoder rewrites in place, or no fence)";
            else if ((d.AuxFlags & 5) != 0 && d.AuxSrcId == 0)
                cacheWhy = "the depth / matte picture's identity is unknown";
            else if (d.TmpCount > 0)
                cacheWhy = "an effect reads other frames (sparky:time): the result depends on pictures this key does not name"; // Stage 08
            else if (FxCacheModeNow() == 1 && d.Fence != 0)
                cacheWhy = "decoder pictures are not kept (SPARKYEDIT_FX_CACHE=still)";
            else if (slotIx < (int)FxCache.size() && FxCache[(size_t)slotIx].Valid && FxCache[(size_t)slotIx].LastUsed == PassRunId)
            {
                cacheWhy = "the slot is used by two draws in the same render";
                dupSlot  = true;
            }
            else
            {
                Fnv f;
                f.Pod((uint32_t)9u);
                f.Pod(EffectEpoch);
                f.Pod(srcId);
                f.Pod(src.W);
                f.Pod(src.H);
                f.Pod(src.Layout);
                f.Pod(src.Hd);
                f.Pod(W);
                f.Pod(H);
                f.Pod(c.PadX);
                f.Pod(c.PadY);
                f.Pod(d.Alpha);
                f.Pod(d.FxAspect);
                f.Pod(d.AuxFlags); // Stage 05: a pass that reads depth / matte depends on those pictures too
                f.Pod(d.AuxSrcId);
                bool animated = false;
                for (size_t pi = 0; pi < res.size(); ++pi)
                {
                    const PlanPass& pass = plan.Passes[pi];
                    f.Pod((uint32_t)pi);
                    f.Pod((uint32_t)pass.Fx.size());
                    f.Pod(res[pi].Pso);
                    for (size_t k = 0; k < pass.Fx.size(); ++k)
                    {
                        const int fx = pass.Fx[k];
                        f.Pod(d.FxIds[fx]);
                        f.Pod((uint8_t)(res[pi].Kept.test(k) ? 1 : 0));
                        f.Bytes(d.FxParams[fx], sizeof(float) * (size_t)kFxFloats);
                        if (d.FxExt)
                            f.Bytes(d.FxExt->V[fx], sizeof(float) * (size_t)kFxExtFloats); // extended parameters: a new value is a new picture
                        if (d.FxMasks)
                            f.Bytes(d.FxMasks->M[fx], sizeof(float) * (size_t)kMaskFloats);
                        animated |= FxClassOf(d.FxIds[fx]).Animated;
                    }
                }
                if (d.FxMasks)
                    f.Bytes(d.FxMasks->Pts, (size_t)std::min(d.FxMasks->PointCount, kMaskPoolPoints) * 2 * sizeof(float));
                if (animated)
                    f.Pod(d.FxTime); // an animated effect sees the time: a new time is a new picture (a paused clip has the same time and hits)
                cacheKey  = f.h;
                cacheable = true;
            }
        }
        if (!cacheable && c.TexPasses() > 0)
        {
            mp.CacheState = 3;
            mp.CacheWhy   = cacheWhy;
            if (!dupSlot && slotIx >= 0 && slotIx < (int)FxCache.size() && FxCache[(size_t)slotIx].Valid)
                UnpinCache(slotIx); // what was kept for this slot is not going to be asked for again
        }
        else if (cacheable)
        {
            if (FxCache.size() < Slots.size())
                FxCache.resize(Slots.size());
            FxCacheEntry& ce = FxCache[(size_t)slotIx];
            const bool    ok = ce.Valid && ce.Hash == cacheKey && ce.W == W && ce.H == H && ce.Pool >= 0 && ce.Pool < (int)TexPool.size() && TexPool[(size_t)ce.Pool].Tex &&
                            TexPool[(size_t)ce.Pool].CacheSlot == slotIx && TexPool[(size_t)ce.Pool].W == W && TexPool[(size_t)ce.Pool].H == H;
            if (ok)
            {
                IShaderResourceBinding* keptSrb = PoolSrb(ce.Pool, s);
                if (keptSrb)
                {
                    hit         = true;
                    inPool      = ce.Pool; // already Busy (kept)
                    inSrb       = keptSrb;
                    inLayout    = -1.f;    // premultiplied
                    inHd        = 0.f;
                    curW        = W;
                    curH        = H;
                    inRoomX     = c.PadX;
                    inRoomY     = c.PadY;
                    ce.LastUsed = PassRunId;
                    TexPool[(size_t)ce.Pool].LastFrame = FrameId;
                    mp.CacheState = 2;
                    mp.CacheSaved = c.PoolPasses();
                    ++MpCacheHits;
                    MpCacheSaved += (uint64_t)c.PoolPasses();
                }
            }
            if (!hit && ce.Valid)
                UnpinCache(slotIx); // the old result is obsolete: its texture is free again, the passes below may even use it as scratch
        }

        for (size_t pi = 0; !hit && pi + 1 < plan.Passes.size(); ++pi)
        {
            const PlanPass&  pass = plan.Passes[pi];
            FxStagef("PassExec: phase 3, draw %zu, texture pass %ld of %zu", di, (long)pi, plan.Passes.size());

            // ---- Stage 6: a Gaussian Blur node
            if (pass.IsHost)
            {
                HostBlurResult hb;
                ITexture*      inT = (inLayout < -0.5f && inPool >= 0) ? TexPool[(size_t)inPool].Tex.RawPtr() : nullptr;
                if (!RunHostBlurPass(d, pass.Fx.empty() ? -1 : pass.Fx[0], inSrb, inT, s.Cb.RawPtr(), inLayout, inHd, d.Alpha, curW, curH, inRoomX, inRoomY, hb))
                {
                    failed  = true;
                    failWhy = hb.Why && hb.Why[0] ? hb.Why : "the Gaussian Blur could not run";
                    break;
                }
                if (hb.Idle)
                {
                    ++mp.HostIdle; // radius 0: the picture goes on unchanged
                    continue;
                }
                GpuSub(SparkyPerf::GpuMpPass0 + (pi < 5 ? (int)pi : 5)); // GPU timing: this pass (summed over the layers of the frame)
                if (inPool >= 0)
                    TexPool[(size_t)inPool].Busy = false; // the blur has read it (recorded): the next pass may write into it
                inPool   = -1;
                inSrb    = hb.Srb;
                inLayout = -1.f; // premultiplied
                inHd     = 0.f;
                curW     = hb.W;
                curH     = hb.H;
                ++mp.HostRan;
                ++mp.PassesRan;
                ++MpTexPasses;
                MpPixels += (uint64_t)hb.W * (uint64_t)hb.H;
                continue;
            }

            // ---- Stage 06: a multi pass effect node (Frame/MultiPass.cpp)
            if (pass.IsMulti)
            {
                MultiPassResult mr;
                ITexture*       inT = (inLayout < -0.5f && inPool >= 0) ? TexPool[(size_t)inPool].Tex.RawPtr() : nullptr;
                if (!RunMultiPassNode(d, pass.Fx.empty() ? -1 : pass.Fx[0], inSrb, inT, s.Cb.RawPtr(), inLayout, inHd, d.Alpha, W, H, inRoomX, inRoomY, c.PadX, c.PadY, mr))
                {
                    failed  = true;
                    failWhy = mr.Why && mr.Why[0] ? mr.Why : "the multi pass effect could not run";
                    break;
                }
                if (mr.Skipped)
                {
                    ++mp.Skipped; // a sub-pass pipeline is still compiling (or failed): nothing drawn, the picture goes on unchanged
                    continue;
                }
                GpuSub(SparkyPerf::GpuMpPass0 + (pi < 5 ? (int)pi : 5)); // GPU timing: this pass (summed over the layers of the frame)
                if (inPool >= 0)
                    TexPool[(size_t)inPool].Busy = false; // the node has read it (recorded): the next pass may write into it
                inPool   = -1;
                inSrb    = mr.Srb;
                inLayout = -1.f; // premultiplied
                inHd     = 0.f;
                curW     = mr.W;
                curH     = mr.H;
                inRoomX  = c.PadX;
                inRoomY  = c.PadY;
                ++mp.MultiRan;
                mp.MultiSub += mr.Ran;
                ++mp.PassesRan;
                ++MpTexPasses;
                MpPixels += mr.Pixels;
                continue;
            }

            const FxMask&   kept = res[pi].Kept; // Stage 9: asked for once above
            IPipelineState* pso  = res[pi].Pso;
            if (!pso || kept.none())
            {
                ++mp.Skipped; // nothing of this pass compiles (those effects are marked failed now): its input goes on unchanged
                continue;
            }
            const int out = AcquirePoolTex(W, H);
            if (out < 0)
            {
                failed = true;
                break;
            }

            PoolTex&      outTex = TexPool[(size_t)out];
            ITextureView* ptv    = outTex.Tex->GetDefaultView(TEXTURE_VIEW_RENDER_TARGET);
            Ctx->SetRenderTargets(1, &ptv, nullptr, RESOURCE_STATE_TRANSITION_MODE_TRANSITION);
            Viewport vp;
            vp.TopLeftX = 0.f;
            vp.TopLeftY = 0.f;
            vp.Width    = (float)W;
            vp.Height   = (float)H;
            Ctx->SetViewports(1, &vp, (Uint32)W, (Uint32)H);
            int fxExtIdx[kMaxFx]; // chain index of the effect in each shader slot (extended parameters, see UploadFxExt)
            int fxExtN = 0;
            {
                MapHelper<Consts> cb(Ctx, s.Cb, MAP_WRITE, MAP_FLAG_DISCARD);
                std::memset(cb.operator->(), 0, sizeof(Consts));
                const Mat4 full = Scale(2.f, 2.f, 1.f); // the unit quad of kVS over the whole render target: uv 0..1 = the picture
                std::memcpy(cb->Mvp, full.m, sizeof(cb->Mvp));
                cb->Mode[0] = inLayout;
                cb->Mode[1] = inHd;
                cb->Mode[2] = 1.f; // the layer's opacity is applied by the last pass
                cb->Mode[3] = d.Alpha;
                cb->TIn[0]  = 1.f;
                cb->TIn[1]  = 1.f;
                cb->TIn[2]  = 1.f;
                cb->TIn[3]  = 1.f;
                // Stage 4: padded picture space (kPSEffectMpFetch). The output covers picture + room; the input is the layer's own picture (pass 0: no room), the texture of the pass before (the same room),
                // or (Stage 6) a blur's result, which covers the extent of what the blur read (inRoom keeps track of it).
                FillAuxConsts(*cb.operator->(), d); // Stage 05: g_TParams.xy = what depth / matte exist (effect passes never carry a transition)
                cb->FxIn[2]  = c.PadX;
                cb->FxIn[3]  = c.PadY;
                cb->Trans[0] = inRoomX;
                cb->Trans[1] = inRoomY;
                int slot = 0;
                for (size_t k = 0; k < pass.Fx.size(); ++k)
                {
                    if (!kept.test(k))
                        continue;
                    for (int f = 0; f < kFxFloats; ++f)
                        cb->FxP[slot][f] = d.FxParams[pass.Fx[k]][f];
                    fxExtIdx[slot] = pass.Fx[k];
                    ++slot;
                    fxExtN = slot;
                }
                cb->FxIn[0] = d.FxTime;
                cb->FxIn[1] = d.FxAspect;
                if (d.FxMasks)
                {
                    int mslot = 0;
                    for (size_t k = 0; k < pass.Fx.size(); ++k)
                    {
                        if (!kept.test(k))
                            continue;
                        for (int f = 0; f < kMaskFloats; ++f)
                            cb->FxM[mslot][f] = d.FxMasks->M[pass.Fx[k]][f];
                        ++mslot;
                    }
                    std::memcpy(cb->FxPts, d.FxMasks->Pts, (size_t)std::min(d.FxMasks->PointCount, kMaskPoolPoints) * 2 * sizeof(float));
                }
            }
            Ctx->SetPipelineState(pso);
            BindDrawAux(inSrb, d); // Stage 05: this draw's depth / matte picture (no-op without)
            UploadFxExt(d, fxExtIdx, fxExtN);
            Ctx->CommitShaderResources(inSrb, RESOURCE_STATE_TRANSITION_MODE_TRANSITION);
            DrawAttribs da;
            da.NumVertices = 6;
            Ctx->Draw(da);
            ClearDrawAux(inSrb, d); // back to the placeholders: a decoder texture must not stay bound to a binding other draws share
            GpuSub(SparkyPerf::GpuMpPass0 + (pi < 5 ? (int)pi : 5)); // GPU timing: this pass (summed over the layers of the frame)

            if (inPool >= 0)
                TexPool[(size_t)inPool].Busy = false; // the pass that read it has been recorded: the next pass may write into it
            inPool   = out;
            inSrb    = PoolSrb(out, s);
            inLayout = -1.f; // premultiplied
            inHd     = 0.f;
            curW     = W;
            curH     = H;
            inRoomX  = c.PadX;
            inRoomY  = c.PadY;
            if (!inSrb)
            {
                failed = true;
                break;
            }
            ++mp.PassesRan;
            ++MpTexPasses;
            MpPixels += (uint64_t)W * (uint64_t)H;
        }
        // Stage 9: a texture the cache keeps must not just be set free: the cache lets go of it first
        auto releaseIn = [&](int pool) {
            if (pool < 0)
                return;
            if (TexPool[(size_t)pool].CacheSlot >= 0)
                UnpinCache(TexPool[(size_t)pool].CacheSlot);
            TexPool[(size_t)pool].Busy = false;
        };
        if (failed)
        {
            // a texture or its binding could not be made (or a blur could not run): the passes already drawn are lost; the layer is drawn without its effects (named in the report)
            releaseIn(inPool);
            mp.PassesRan = 0;
            mp.HostRan   = 0;
            mp.HostIdle  = 0;
            mp.MultiRan  = 0;
            mp.MultiSub  = 0;
            plain(failWhy);
            continue;
        }

        const bool compiling = PsoWaitCount != wait0; // Stage 8: a pass pipeline of this layer is still compiling: its pass was skipped this frame
        mp.Compiling         = compiling;

        // Stage 7: the transition pass reads the last texture with the room of the QUAD (the same room, kPSTransitionMpFetch): when what it reads has another room (nothing in front made the room: every pass that makes it
        // failed to build, or only a blur at the start ran) the picture would be stretched over the bigger quad: the layer is held back.
        if (transPass && padded && (std::fabs(inRoomX - c.PadX) > 1e-4f || std::fabs(inRoomY - c.PadY) > 1e-4f))
        {
            releaseIn(inPool);
            mp.PassesRan = 0;
            mp.HostRan   = 0;
            mp.HostIdle  = 0;
            mp.MultiRan  = 0;
            mp.MultiSub  = 0;
            if (compiling)
                hold();
            else
                plain("the texture in front of the transition does not cover the room the layer's pad effects need");
            continue;
        }

        // A padded layer whose last pass cannot give it its room would be drawn from a picture without room over the BIGGER quad (stretched): it is held back (not drawn) with the reason in the report.
        // That is: the passes before the last one made no room (every pass that makes it failed to build, or only a blur at the start ran) and the last pass cannot make it either (it is a bare blur copy, or it does not build).
        if (padded && inRoomX <= 0.f && inRoomY <= 0.f && !(lastPso && lastKept.any()))
        {
            releaseIn(inPool);
            mp.PassesRan = 0;
            mp.HostRan   = 0;
            mp.HostIdle  = 0;
            mp.MultiRan  = 0;
            mp.MultiSub  = 0;
            if (compiling)
                hold();
            else
                plain(present ? "the last pass is a Gaussian Blur and nothing in front of it made the room the layer's pad effects need" : "no pass pipeline of the padded layer could be built");
            continue;
        }

        // ---- Stage 9: a MISS keeps what the passes before the last one made (only when every one of them really ran: a skipped or still compiling pass makes a result that is not the real one)
        if (cacheable && !hit && inPool >= 0 && !compiling && mp.Skipped == 0 && mp.PassesRan == c.PoolPasses() && slotIx >= 0 && slotIx < (int)FxCache.size())
        {
            FxCacheEntry& ce = FxCache[(size_t)slotIx];
            TexPool[(size_t)inPool].CacheSlot = slotIx;
            ce.Valid      = true;
            ce.Hash       = cacheKey;
            ce.Pool       = inPool;
            ce.W          = W;
            ce.H          = H;
            ce.LastUsed   = PassRunId;
            mp.CacheState = 1;
            ++MpCacheMisses;
        }
        else if (cacheable && !hit)
        {
            mp.CacheState = 3;
            mp.CacheWhy   = compiling ? "a texture pass is still compiling" : "a texture pass was skipped";
        }

        mp.Active    = true;
        mp.Present   = present;
        mp.W         = c.TexPasses() > 0 ? W : 0;
        mp.H         = c.TexPasses() > 0 ? H : 0;
        mp.SrcW      = src.W;
        mp.SrcH      = src.H;
        mp.FullW     = c.FullW;
        mp.FullH     = c.FullH;
        mp.PadX      = c.PadX;
        mp.PadY      = c.PadY;
        mp.InPadX    = inRoomX;
        mp.InPadY    = inRoomY;
        mp.Degraded  = c.Degraded;
        mp.Depth     = c.Depth;
        mp.Layout    = inLayout;
        mp.Hd        = inHd;
        mp.FinalSrb  = inSrb;
        mp.FinalPso  = transPass ? transPso : ((lastPso && lastKept.any()) ? lastPso : nullptr);
        mp.FinalKept = lastKept;
        mp.FinalFx   = last.Fx;
        mp.IsTransition = transPass;
        ++MpLayerCount;
        if (c.TexPasses() > 0 && (W < c.FullW || H < c.FullH))
            ++MpScaled;
        if (c.Degraded)
            ++MpDegradedCount;
        if (c.PadX > 0.f || c.PadY > 0.f)
            ++MpPadded;
    }

    // textures nobody has used for a while (a few seconds) are given back, so a removed effect does not keep video sized memory
    for (PoolTex& p : TexPool)
    {
        if (p.Tex && !p.Busy && FrameId > p.LastFrame + 300)
            p = PoolTex{};
    }
    MpPoolKB = (PoolBytes() + HostBlurBytes() + MultiWorkBytes()) / 1024ull; // Stage 6: the blur nodes' textures count too
    {
        uint64_t keptBytes = 0; // Stage 9: memory the static result cache keeps (the same textures are inside MpPoolKB)
        for (const FxCacheEntry& e : FxCache)
        {
            if (e.Valid && e.Pool >= 0 && e.Pool < (int)TexPool.size())
                keptBytes += TexPool[(size_t)e.Pool].Bytes();
        }
        MpCacheKB = keptBytes / 1024ull;
    }
}
