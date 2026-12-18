// Shadows/RtFrame.cpp: per frame ray traced shadow setup: gathering casters and the TLAS update. When shadows are off (host switch or the A/B probe) nothing here runs; the diagnostics strings are
// rebuilt once per ~30 frames, not every frame (SPARKYEDIT_SHADOW_DIAG=1 restores every frame).
#include "Internal/RendererContext.h"

// Which shadow state this frame is in (SparkyPerf::CostStateId) and for how many frames in a row; GPU samples of the first frames after a change are not counted.
void SRRenderer::CostStateUpdate()
{
    const int st = CostPrepassOnly ? SparkyPerf::kStatePrepassOnly : ((RtActiveFrame || RtBulbBits != 0) ? SparkyPerf::kStateFull : SparkyPerf::kStateOff);
    if (st != CostState)
    {
        CostState    = st;
        CostStateAge = 0;
    }
    else if (CostStateAge < 1000000)
        ++CostStateAge;
}

// Gathers this frame's shadow casters and sets up the ray traced shadows (RtSetupFrame: the TLAS and which lights are traced). Sets what UpdateLights uploads (RtLight, RtBulbBits).
// There is no shadow map: the receivers trace their rays (or read the shadow mask) and where ray tracing is not available nothing casts a shadow.
void SRRenderer::RenderRtShadows()
{
    // Do the diagnostics strings this frame? Once per ~30 frames, when the tracing state changed, or every frame with SPARKYEDIT_SHADOW_DIAG=1 (they were ~15-20 us per frame).
    static const bool s_diagEveryFrame = GetEnvInt("SPARKYEDIT_SHADOW_DIAG", 0) != 0;
    RtDiagNow = s_diagEveryFrame || RtDiagForce || --RtDiagCountdown <= 0;
    if (RtDiagNow)
    {
        RtDiagCountdown = 30;
        RtDiagForce     = false;
    }

    // Would the host's settings trace shadows this frame? (the same test RtSetupFrame makes)
    const bool wantRtSun   = g_sunShadowType.load() == 0;
    const bool wantRtBulbs = (g_bsEnabled.load() != 0) && (g_lightShadowType.load() == 0);
    const bool hostOn      = RtSet.Enabled && RtWanted && RtShadersOk && Rt.Supported() && RtSet.Strength > 0.001f && (wantRtSun || wantRtBulbs);
    CostPrepassOnly        = false;
    if (!hostOn || CostForce == 0 || CostForce == 1)
    {
        // Shadows are off (the host's switch, or the A/B probe's Off / pre pass only state): NOTHING shadow related runs, not even the caster walk, the light selection or the strings.
        RtLight       = -1;
        RtActiveFrame = false;
        RtBulbBits    = 0;
        RtCasterCount = 0;
        if (RtWasTracing)
            RtDiagForce = true;
        RtWasTracing    = false; // the TLAS is bound again when tracing resumes
        CostPrepassOnly = hostOn && CostForce == 1 && RtMode >= 7;
        if (RtDiagNow)
        {
            char b[320];
            std::snprintf(b, sizeof(b), "shadows %s, strength %.2f, RtWanted %d, shaders %d, supported %d, status '%s' -> NOT TRACING (%s)", RtSet.Enabled ? "on" : "OFF", RtSet.Strength,
                          RtWanted ? 1 : 0, RtShadersOk ? 1 : 0, Rt.Supported() ? 1 : 0, RtStatus.c_str(),
                          !hostOn ? "one of the above is off / zero" : (CostForce == 0 ? "A/B probe: Off" : "A/B probe: pre pass only"));
            RtDiag = b;
            std::snprintf(g_ctxBuf, sizeof(g_ctxBuf), "%s | %s", RtDiag.c_str(), RtBench.c_str());
        }
        CostStateUpdate();
        return;
    }

    SparkyPerf::Scoped perfRtTotal(SparkyPerf::RtShadowTotal); // all CPU shadow setup before the scene pass
    const bool wasTracingBefore = RtWasTracing;
    // Who may cast: opaque meshes / model parts only (a blended model and a faint mesh do not cast)
    std::vector<RtCaster> casters;
    {
    SparkyPerf::Scoped perfGather(SparkyPerf::CasterGather);
    casters.reserve(Draws.size());
    for (const DrawCmd& d : Draws)
    {
        if (d.Mesh < 0 || d.Opacity < 0.5f || d.Unlit || IsBlendedModel(d)) // an unlit object (a skybox) has no light interaction: it casts no shadow either
            continue;
        if (d.Mesh >= 2)
        {
            const size_t k = (size_t)(d.Mesh - 2);
            if (!ModelReady || k >= ModelParts.size() || !ModelParts[k].Used)
                continue;
        }
        RtCaster c;
        c.Mesh   = d.Mesh;
        c.Model  = d.Model;
        c.Warped = d.Warped;
        c.Filter = d.Mesh >= 2 ? std::clamp(d.Filter, 0, 2) : 0;
        if (d.Warped)
            std::memcpy(c.Warp, d.Warp, sizeof(c.Warp));
        casters.push_back(c);
    }
    }

    RtCasterCount = (int)casters.size();
    RtSetupFrame(casters);
    if (RtDiagNow)
    {
        SparkyPerf::Scoped perfCtx(SparkyPerf::RtCtxString);
        std::snprintf(g_ctxBuf, sizeof(g_ctxBuf), "%s | %s", RtDiag.c_str(), RtBench.c_str());
    }
    if (RtWasTracing != wasTracingBefore)
        RtDiagForce = true; // tracing started / stopped: the next frame explains why
    CostStateUpdate();
}

// Ray traced lights: when the RT path is ready, this frame's casters go into the TLAS and the receivers trace rays: for the Sun (RtLight = its index, the first Sun that may cast)
// and for every bulb (point light) that may cast (RtBulbBits). RtActiveFrame is true when the sun is handled here (even with nothing to trace). Where nothing is traced
// (ray tracing not available, shadows off, nothing may cast) nothing casts a shadow: there is no shadow map to fall back to.
void SRRenderer::RtSetupFrame(const std::vector<RtCaster>& casters)
{
    SparkyPerf::Lap perf(SparkyPerf::LightSelect); // nanosecond phases (ShadowPerf.h); an early return ends the running phase
    RtLight       = -1;
    RtActiveFrame = false;
    RtBulbBits    = 0;
    const bool wasTracing = RtWasTracing;
    RtWasTracing          = false; // set again below when this frame traces
    if (RtDiagNow)
    {
        SparkyPerf::FineScoped perfDiag(SparkyPerf::LightDiagStrings);
        char b[256];
        std::snprintf(b, sizeof(b), "shadows %s, strength %.2f, softness %.2f, bias x%.2f, RtWanted %d, shaders %d, supported %d, status '%s'",
                      RtSet.Enabled ? "on" : "OFF", RtSet.Strength, RtSet.Softness, RtSet.BiasScale,
                      RtWanted ? 1 : 0, RtShadersOk ? 1 : 0, Rt.Supported() ? 1 : 0, RtStatus.c_str());
        RtDiag = b;
    }
    if (!RtSet.Enabled || !RtWanted || !RtShadersOk || !Rt.Supported() || RtSet.Strength <= 0.001f)
    {
        if (RtDiagNow)
            RtDiag += " -> NOT TRACING (one of the above is off / zero)";
        return;
    }
    const int n  = std::min((int)Lights.size(), kMaxLights);
    int       li = -1;
    unsigned  bulbs = 0; // the bulbs that may cast
    int       bulbCount = 0;
    // Each traced bulb adds ray queries to EVERY lit pixel, so the number is capped (a GPU timeout otherwise). SPARKYEDIT_RT_BULBS=0 (or the Scene Settings switch) turns bulb shadows off: the bulbs then cast none.
    const bool wantRtSun   = g_sunShadowType.load() == 0;
    const bool bulbsOn     = (g_bsEnabled.load() != 0) && (g_lightShadowType.load() == 0);
    const int  maxBulbs    = std::clamp(g_bsMaxBulbs.load(), 0, 7); // up to 7 traced bulbs (the mask holds 7; the renderer has 8 lights in all, the sun is one)
    for (int i = 0; i < n; ++i)
    {
        const SRLight& l = Lights[(size_t)i];
        if (l.RangePad[1] <= 0.5f)
            continue;
        if (l.VecType[3] < 0.5f)
        {
            if (wantRtSun && li < 0)
                li = i;
        }
        else if (bulbsOn && bulbCount < maxBulbs)
        {
            bulbs |= 1u << i; // the bulbs beyond the cap cast no shadow
            ++bulbCount;
        }
    }
    if (RtDiagNow)
    {
        SparkyPerf::FineScoped perfDiag(SparkyPerf::LightDiagStrings);
        RtDiag += "; lights:";
        for (int i = 0; i < n; ++i)
        {
            char b[96];
            std::snprintf(b, sizeof(b), " [%d %s mayCast=%d]", i, Lights[(size_t)i].VecType[3] < 0.5f ? "sun" : "point", Lights[(size_t)i].RangePad[1] > 0.5f ? 1 : 0);
            RtDiag += b;
        }
        if (n == 0)
            RtDiag += " none";
    }
    if (li < 0 && bulbs == 0)
    {
        if (RtDiagNow)
            RtDiag += " -> NOT TRACING (no Sun or Light with Cast Shadows ticked in its Light effect)";
        return; // nothing may cast
    }
    RtActiveFrame = li >= 0;

    RtBuildPendingGeometry(this); // model parts uploaded while shadows were off (their BLAS was skipped, see SR_ModelPartCreate)

    perf.To(SparkyPerf::InstanceBuild);
    std::vector<SparkyRt::Instance> inst;
    inst.reserve(casters.size());
    for (const RtCaster& c : casters)
    {
        if (c.Mesh >= 2)
        {
            const size_t k = (size_t)(c.Mesh - 2);
            if (k >= ModelParts.size())
                continue;
            if (ModelParts[k].Cutout && RtMode == 5) // measuring variant: cut outs left out
                continue;
            if (ModelParts[k].Cutout && !Rt.Cutouts().Has((int)k)) // a cut out part whose alpha could not be registered (the pool could not grow: out of GPU memory) would be solid: it casts nothing
                continue;
        }
        SparkyRt::Instance in;
        in.Geometry = c.Mesh;
        if (c.Mesh >= 2 && ModelParts[(size_t)(c.Mesh - 2)].Cutout)
            in.Custom = (int)SparkyRt::CustomId((uint32_t)(c.Mesh - 2), c.Filter); // the shader finds the part's alpha with it, and reads it the way the draw's texture filter does
        in.Model    = c.Model;
        in.Warped   = c.Warped;
        if (c.Warped)
            std::memcpy(in.Warp, c.Warp, sizeof(in.Warp));
        inst.push_back(in);
    }
    g_stage = "RtSetupFrame: TLAS update";
    perf.To(SparkyPerf::kNone); // Update times its own phases
    const bool built = Rt.Update(inst);
    perf.To(SparkyPerf::RtPostUpdate);
    g_stage = "RtSetupFrame: after TLAS update";
    if (RtDiagNow)
    {
        SparkyPerf::FineScoped perfBench(SparkyPerf::RtBenchString);
        static const char* kNames[] = {"as shipped", "adaptive rays", "adaptive rays + one texel alpha", "one ray", "cut out candidates rejected, no alpha reads", "cut outs not in the TLAS", "sun not traced",
                                         "adaptive rays + depth pre pass", "depth pre pass only (12 rays)", "one ray + depth pre pass",
                                         "shadow mask, 1/2 resolution, up to 8 rays (High)", "shadow mask, 1/3 resolution, up to 4 rays (Medium)", "shadow mask, 1/4 resolution, one ray (Low)",
                                         "shadow mask, full resolution, one ray", "shadow mask, half resolution, no rays", "shadow mask, full resolution, up to 12 rays (Ultra)",
                                         "shadow mask, full resolution, 16 rays, no hacks (True RT)"};
        int cutInst = 0, opInst = 0;
        long long cutTris = 0, opTris = 0;
        for (const RtCaster& c : casters)
        {
            const size_t k = c.Mesh >= 2 ? (size_t)(c.Mesh - 2) : (size_t)-1;
            const bool   isModel = k < ModelParts.size();
            const long long tris = isModel ? (long long)ModelParts[k].IndexCount / 3 : 12;
            if (isModel && ModelParts[k].Cutout)
            {
                ++cutInst;
                cutTris += tris;
            }
            else
            {
                ++opInst;
                opTris += tris;
            }
        }
        char b[420];
        std::snprintf(b, sizeof(b), "rt variant %d (%s) | casters: %d opaque instances (%lld tris), %d cut out instances (%lld tris), %d in the TLAS, %d cut out parts registered | canvas %dx%d, MSAA x%d, scene view %s",
                      RtMode, RtMode >= 0 && RtMode <= 16 ? kNames[RtMode] : "unknown", opInst, opTris, cutInst, cutTris, (int)inst.size(), Rt.Cutouts().Parts(), CanvasW, CanvasH, SampleCount, ViewActive ? "yes" : "no");
        RtBench = b;
    }
    SparkyPerf::FineScoped perfDiag2(SparkyPerf::RtDiagString); // the rest of RtPostUpdate except the TLAS binding
    if (RtDiagNow)
    {
        char b[200];
        std::snprintf(b, sizeof(b), "; casters %d, in the TLAS %d, TLAS %s -> %s (sun = light %d, traced bulbs = lights 0x%02x)", (int)casters.size(), (int)inst.size(), built ? "built" : "FAILED",
                      built ? "TRACING" : "NOT TRACING (the TLAS could not be built)", li, built ? bulbs : 0u);
        RtDiag += b;
    }
    if (built)
    {
        RtLight    = li;
        RtBulbBits = bulbs;
        if (Rt.TlasEpoch() != RtBoundEpoch || !wasTracing || RtBindInfo.empty())
        {
            perfDiag2.Stop(); // the binding has its own phase
            {
                SparkyPerf::FineScoped perfBind(SparkyPerf::TlasBind);
                BindTlasEverywhere(); // also whenever tracing resumes after a pause (cast shadows toggled, the light changed)
            }
        }
    }
    RtWasTracing = built;
    PerfAcc.Add(SparkyPerf::InfoTlasRebuilt,   (built && Rt.LastStats().Rebuilt) ? 1u : 0u);
    PerfAcc.Add(SparkyPerf::InfoTlasInstances, (uint64_t)inst.size());
    if (RtDiagNow)
    {
        RtDiag += "; " + (RtBindInfo.empty() ? std::string("TLAS never bound") : RtBindInfo) + ", TLAS epoch " + std::to_string((unsigned)Rt.TlasEpoch());
        // Errors the graphics layer reported since the start (a failed BLAS / TLAS build or a bad resource state shows up here and nowhere else)
        RtDiag += g_errorTrail.empty() ? std::string("; Diligent errors: none") : "; Diligent errors:" + g_errorTrail.substr(g_errorTrail.size() > 700 ? g_errorTrail.size() - 700 : 0);
    }
}
