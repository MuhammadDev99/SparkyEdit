// Frame/RenderCanvas.cpp: pass 1: compositing every queued draw into the canvas texture. Split out of the former SceneRenderer.cpp; the code is unchanged.
#include <cmath>
#include "Internal/RendererContext.h"
#include "Frame/ChainPlanner.h"
#include "Shaders/SparkyStdUse.h" // SparkyBackdropEnabled (Stage 07)

bool SparkyEnsureIsoDepthMerge(SRRenderer& r, IPipelineState*& pso, IShaderResourceBinding*& srb, ITexture* alphaTex); // Frame/Canvas.cpp

// Pass 1: composite every layer into the canvas texture, at the project's resolution (CanvasW x CanvasH pixels).
// Draws run in timeline order. A flat layer is a painter's-order quad (no depth). A mesh is depth-tested against the meshes drawn since the last flat layer:
// the depth buffer is cleared every time a flat layer follows a mesh, so flat layers and meshes keep their timeline order, while meshes intersect each other properly.
void SRRenderer::RenderCanvas()
{
    CanvasValid = false;
    MaskLive    = false;
    BackdropGroupFirst = BackdropGroupEnd = 0; // Stage 07: no copy of the canvas is taken yet in this frame
    BackdropCopies = BackdropShared = BackdropPixels = 0;
    GridDraws = GridCutDraws = GridTriangles = 0; // Stage 10
    SceneBlockActive = false;                     // Stage 11
    SceneRoleMask    = 0;
    PrepassRan  = false;
    ++MaskFrameSerial;     // one canvas frame (the temporal shadow mask accumulates across consecutive frames)
    MaskRunsThisFrame = 0;
    bool canvasOk;
    {
        SparkyPerf::Scoped perfEnsure(SparkyPerf::CanvasEnsure);
        canvasOk = EnsureCanvas(CanvasW, CanvasH);
    }
    if (!canvasOk)
        return;

    // World -> clip: the canvas fills the whole texture (no letterbox here, that happens in the blit)
    const float canvasAspect = (float)CanvasW / (float)CanvasH;
    const float halfH        = kCanvasWorldHeight / 2.f;
    const float halfW        = halfH * canvasAspect;

    // Flat layers: Z is flattened (their matrices already carry the perspective fold when the camera is a perspective one)
    Mat4 viewProj = Scale(1.f / halfW, 1.f / halfH, 0.f);

    // Meshes: the same camera, plus a depth term. clip.z = a * z + b * w, so the depth the GPU sees (clip.z / clip.w) is monotonic in world Z.
    //   orthographic (w = 1):  z in [-R, +R] -> depth 1 .. 0
    //   perspective  (w = 1 - z / d): a = -1 / (10 d), b = 0.9 -> depth 0.9 at z = 0, 1 far away, 0 at z = 0.9 d (nearer than that is cut off)
    Mat4  fold = Identity();
    float a, b;
    if (CameraDistance > 0.f)
    {
        fold.m[11] = -1.f / CameraDistance; // M34, exactly like SceneProjection.Apply on the C# side
        a          = -0.1f / CameraDistance;
        b          = 0.9f;
    }
    else
    {
        constexpr float kOrthoDepthRange = 50.f;
        a = -1.f / (2.f * kOrthoDepthRange);
        b = 0.5f;
    }
    Mat4 meshViewProj{};
    meshViewProj.m[0]  = 1.f / halfW;
    meshViewProj.m[5]  = 1.f / halfH;
    meshViewProj.m[10] = a;
    meshViewProj.m[14] = b;
    meshViewProj.m[15] = 1.f;
    Mat4 camera = Mul(fold, meshViewProj);

    // Scene view: one free camera for everything (flat pictures included, they are world quads there)
    if (ViewActive)
    {
        viewProj     = ViewProj;
        meshViewProj = ViewProj;
        camera       = ViewProj;
    }

    // Pass log (SPARKYEDIT_PASS_LOG=2): after every pass the CPU waits for the GPU and writes the pass's time to SceneRenderer_crash.log. A frame that freezes the viewer then shows
    // WHICH pass the GPU is stuck in (the last "waiting for" line without a "finished" line), and a slow frame lists the time of every pass. Slows everything down: debugging only.
    // Requires >= 2 so a leftover SPARKYEDIT_PASS_LOG=1 in the environment does not stall the GPU 5 times per frame and write SceneRenderer_lastpass.txt 10 times per frame.
    static const bool s_passLog = GetEnvInt("SPARKYEDIT_PASS_LOG", 0) >= 2;
    auto              passT0   = std::chrono::steady_clock::now();
    bool              maskTried = false, maskRan = false; // this frame: was the shadow mask pass attempted, and did it succeed (if not, every draw traces its own rays in its pixel shader)
    auto              passDone = [&](const char* name)
    {
        if (!s_passLog || g_deviceLost)
            return;
        char state[400];
        std::snprintf(state, sizeof(state), "draws %d, RtMode %d, sun traced %d, bulbs 0x%X, mask live %d, canvas %dx%d, scene view %d, mask pass possible %d tried %d ran %d, prepass on %d", (int)Draws.size(), RtMode, RtActiveFrame ? 1 : 0, (unsigned)RtBulbBits, MaskLive ? 1 : 0, CanvasW, CanvasH, ViewActive ? 1 : 0, MaskModeOn() ? 1 : 0, maskTried ? 1 : 0, maskRan ? 1 : 0, ((RtMode >= 7 && (RtActiveFrame || RtBulbBits != 0)) || CostPrepassOnly) ? 1 : 0);
        // The file SceneRenderer_lastpass.txt always holds what the GPU is doing right now: if the viewer freezes, it names the pass (and the scene state) that never finished.
        auto writeLast = [&](const char* text)
        {
            FILE* f = nullptr;
            if (fopen_s(&f, "SceneRenderer_lastpass.txt", "w") == 0 && f)
            {
                std::fputs(text, f);
                std::fclose(f);
            }
        };
        char buf[600];
        std::snprintf(buf, sizeof(buf), "WAITING for the GPU to finish '%s' (not finished yet if you read this during a freeze)\n%s\n", name, state);
        writeLast(buf);
        Ctx->Flush();
        Ctx->WaitForIdle();
        const auto   now = std::chrono::steady_clock::now();
        const double ms  = std::chrono::duration<double, std::milli>(now - passT0).count();
        std::snprintf(buf, sizeof(buf), "idle: last pass '%s' finished in %.1f ms\n%s\n", name, ms, state);
        writeLast(buf);
        if (ms > 20.0) // only slow passes go to the log
            CrashLogf("pass log: SLOW '%s' took %.1f ms (%s)", name, ms, state);
        passT0 = now;
        CheckDeviceLost(name);
    };
    passDone("start of frame (earlier work)");

    // Per frame counters for the ShadowPerformance log (added once per frame at the end) and the per draw GPU sample (SPARKYEDIT_SHADOW_PERF_DRAWS=1): a rotating ~8 of the frame's mesh draws
    // per pass get a timestamp before and after, so their own GPU time lands in the table the host prints (the segments still belong to GpuPrepass / GpuColorDraws, the sums stay exact).
    uint64_t cntPrePos = 0, cntPreRuns = 0, cntPreDraws = 0, cntPreTris = 0, cntColDraws = 0, cntColTris = 0, cntBlended = 0, cntFlat = 0;
    const bool drawProf = GpuDrawProfile && GpuFrameOpen;
    int        meshDrawCount = 0;
    if (drawProf)
        for (const DrawCmd& dc : Draws)
            meshDrawCount += dc.Mesh >= 0 ? 1 : 0;
    const int profStride = std::max(1, meshDrawCount / 8);
    const int profRot    = (int)(MaskFrameSerial % 1000003ull);
    int       preIdx = 0, preTaken = 0, colIdx = 0, colTaken = 0;
    auto sampleNow = [&](int& idx, int& taken) {
        const bool s = drawProf && taken < 8 && ((idx + profRot) % profStride) == 0;
        ++idx;
        if (s)
            ++taken;
        return s;
    };
    auto drawClass = [&](const DrawCmd& dc) {
        if (dc.Mesh < 2)
            return 0;
        const size_t k = (size_t)(dc.Mesh - 2);
        return (k < ModelParts.size() && ModelParts[k].Cutout) ? 2 : 1;
    };

    const auto shadowT0 = std::chrono::steady_clock::now();
    g_stage = "RenderRtShadows";
    // Dual-viewport cadence throttling (opt-in via SPARKYEDIT_RT_DUAL_THROTTLE=1): disabled by default so secondary viewports update shadows at full frame rate.
    static const bool s_dualThrottle = GetEnvInt("SPARKYEDIT_RT_DUAL_THROTTLE", 0) != 0;
    bool bgReuseMask = false;
    if (s_dualThrottle && D12)
    {
        const uint64_t nowNs = SparkyPerf::NowNs();
        if (ViewActive)
        {
            g_lastSceneViewActiveNs.store(nowNs, std::memory_order_relaxed);
        }
        else if (MaskTex && MaskHistValid && MaskPrevCamValid && (RtActiveFrame || RtBulbBits != 0) && (MaskFrameSerial & 7ull) != 0ull)
        {
            const uint64_t lastActive = g_lastSceneViewActiveNs.load(std::memory_order_relaxed);
            if (lastActive != 0 && nowNs >= lastActive && (nowNs - lastActive) < 250000000ull)
            {
                bool camSame = true;
                for (int i = 0; i < 16; ++i)
                {
                    const float ca = MaskPrevCam.m[i], cb = camera.m[i];
                    if (std::fabs(ca - cb) > 1e-6f * std::max(1.f, std::max(std::fabs(ca), std::fabs(cb))))
                    {
                        camSame = false;
                        break;
                    }
                }
                bgReuseMask = camSame;
            }
        }
    }
    if (bgReuseMask)
    {
        CostStateUpdate();
    }
    else
    {
        RenderRtShadows(); // before the canvas pass: the TLAS of this frame and the lights' shadow constants
    }
    RenderSunShadowMap(camera); // normal (cascaded shadow map) sun shadow when not ray traced
    if (GpuFrameOpen)
    {
        // which shadow state (off / pre pass only / full) this frame is in: GpuPoll files the GPU times of the frame under it
        GpuSlot& gs    = GpuRing[GpuCur];
        gs.CostState   = CostState;
        gs.CostSettled = CostStateAge >= kCostSettleFrames;
    }
    passDone("RenderRtShadows (BLAS / TLAS)");
    GpuMark(1);
    LastStats.ShadowMs = std::chrono::duration<double, std::milli>(std::chrono::steady_clock::now() - shadowT0).count();

    SparkyPerf::Scoped perfSetup(SparkyPerf::CanvasSetup);

    // Upload the frame's batched GPU text vertices once, and pre-render any text layer that needs an offscreen texture (shader transitions, shader effects, or <100% opacity with overlapping passes)
    if (!FrameTextVertices.empty() && TextPso && TextSrb && TextCb)
    {
        const Uint32 need = (Uint32)FrameTextVertices.size();
        if (!TextVb || TextVbCapacity < need)
        {
            Uint32 cap = std::max<Uint32>(4096u, TextVbCapacity);
            while (cap < need)
                cap *= 2;
            BufferDesc bd;
            bd.Name           = "Sparky text vertices";
            bd.Size           = (Uint64)cap * sizeof(TextVertex);
            bd.Usage          = USAGE_DYNAMIC;
            bd.BindFlags      = BIND_VERTEX_BUFFER;
            bd.CPUAccessFlags = CPU_ACCESS_WRITE;
            TextVb.Release();
            Device->CreateBuffer(bd, nullptr, &TextVb);
            TextVbCapacity = TextVb ? cap : 0;
            TextVbDirty    = true;
        }
        // Upload on EVERY draw, not only when SR_AddLayerText queued something new: the buffer is USAGE_DYNAMIC, so its contents are only valid for the draw that wrote it.
        // SR_Redraw (the scene viewer moving its free camera over the same queue) draws again without new vertices; skipping the upload there made the GPU read stale
        // dynamic memory, which showed up as huge stretched glyph streaks in the scene viewer.
        if (TextVb)
        {
            MapHelper<TextVertex> map(Ctx, TextVb, MAP_WRITE, MAP_FLAG_DISCARD);
            std::memcpy(map.operator->(), FrameTextVertices.data(), (size_t)need * sizeof(TextVertex));
            TextVbDirty = false;
        }

        // GPU drop shadows of the text layers: rendered (or kept from the last frame) before any pass that draws text
        if (TextVb)
            PrepareTextShadows();

        if (TextVb && TextRtPso && TextRtSrb)
        {
            const Mat4 ortho = Scale(2.f, 2.f, 1.f);
            for (const DrawCmd& d : Draws)
            {
                if (!d.IsText || d.Slot < 0 || d.Slot >= (int)Slots.size())
                    continue;
                const bool depthQuad = (d.Depth || ViewActive) && PsoDepth;
                const bool needsRt   = (d.FxCount > 0) || (!depthQuad && d.TransEffect > 0) || (!depthQuad && (d.PairRole >= 0 || d.SceneRole >= 0 || d.MatteRole >= 0 || d.MatteMode > 0)) || (d.Opacity < 0.999f && d.TextOverlap); // effects also run on a text of the 3D scene (transitions are flat only)
                if (!needsRt)
                    continue;

                Slot& s = Slots[d.Slot];
                if (!EnsureTextRt(s, d.TextWidth, d.TextHeight))
                    continue;

                ITextureView* textRtv = s.TextRT->GetDefaultView(TEXTURE_VIEW_RENDER_TARGET);
                Ctx->SetRenderTargets(1, &textRtv, nullptr, RESOURCE_STATE_TRANSITION_MODE_TRANSITION);
                const float clearZero[] = {0.f, 0.f, 0.f, 0.f};
                Ctx->ClearRenderTarget(textRtv, clearZero, RESOURCE_STATE_TRANSITION_MODE_TRANSITION);

                if (d.TextVertexCount > 0)
                {
                    Viewport tvp;
                    tvp.TopLeftX = 0.f;
                    tvp.TopLeftY = 0.f;
                    tvp.Width    = (float)s.TextRtW;
                    tvp.Height   = (float)s.TextRtH;
                    Ctx->SetViewports(1, &tvp, (Uint32)s.TextRtW, (Uint32)s.TextRtH);

                    Ctx->SetPipelineState(TextRtPso);
                    {
                        MapHelper<TextConsts> cb(Ctx, TextCb, MAP_WRITE, MAP_FLAG_DISCARD);
                        std::memcpy(cb->Mvp, ortho.m, sizeof(cb->Mvp));
                        cb->Params[0] = 1.f;
                        cb->Params[1] = cb->Params[2] = cb->Params[3] = 0.f;
                        cb->Plane[0] = cb->Plane[1] = cb->Plane[2] = cb->Plane[3] = 0.f;
                    }
                    if (IShaderResourceVariable* sv = TextRtSrb->GetVariableByName(SHADER_TYPE_PIXEL, "g_Shadow"))
                        sv->Set(ShadowViewFor(d));
                    Ctx->CommitShaderResources(TextRtSrb, RESOURCE_STATE_TRANSITION_MODE_TRANSITION);
                    IBuffer* vbs[]  = {TextVb};
                    Uint64   offs[] = {0};
                    Ctx->SetVertexBuffers(0, 1, vbs, offs, RESOURCE_STATE_TRANSITION_MODE_TRANSITION, SET_VERTEX_BUFFERS_FLAG_RESET);

                    DrawAttribs da;
                    da.NumVertices         = d.TextVertexCount;
                    da.StartVertexLocation = d.TextFirstVertex;
                    Ctx->Draw(da);
                }
            }
        }
    }

    // GPU particle clouds: sorted far to near for THIS pass's camera and uploaded (the scene view may have moved its camera since the last pass)
    PrepareParticles(camera);

    // The effect passes (Frame/PassExecutor.cpp): flat layers whose plan has two or more passes get every pass but the last drawn into textures here (the pass pool, and the textures of the Gaussian Blur
    // nodes: a blur is a node of the chain at its real position); the canvas pass below draws the last pass. After the text pre render (a text layer is read from its target), before the canvas is bound.
    PumpPipelines(); // asynchronous effect pipelines that finished (logged, the host redraws), and the start up warm up
    GpuSub(SparkyPerf::GpuPrePasses); // GPU timing: text pre render + particles are closed here, so the passes below are timed on their own
    PrepareTemporal(); // Stage 08: the pictures of the time windows (FetchAt) into one texture array per layer, before any pass draws
    PrepareChainPasses();
    GpuSub(SparkyPerf::GpuPrePasses); // GPU timing: whatever PrepareChainPasses did outside its own marks (Gaussian Blur nodes)

    ITextureView* rtv = (CanvasMS ? CanvasMS : CanvasRT)->GetDefaultView(TEXTURE_VIEW_RENDER_TARGET);
    ITextureView* dsv = CanvasDS->GetDefaultView(TEXTURE_VIEW_DEPTH_STENCIL);
    ITextureView* const mainRtv = rtv; // `rtv` is the target the draws go into right now: the canvas, or IsoMS/IsoRT while an isolated 3D object draws
    int                 isoPlainMaskSaved = -1; // fallback only: MaskLive saved while an un-isolated fallback block draws inline without prepass
    Ctx->SetRenderTargets(1, &rtv, dsv, RESOURCE_STATE_TRANSITION_MODE_TRANSITION);

    // The canvas itself: opaque black, far depth
    const float black[] = {ViewActive ? ViewClear[0] : 0.f, ViewActive ? ViewClear[1] : 0.f, ViewActive ? ViewClear[2] : 0.f, 1.f};
    Ctx->ClearRenderTarget(rtv, black, RESOURCE_STATE_TRANSITION_MODE_TRANSITION);
    Ctx->ClearDepthStencil(dsv, CLEAR_DEPTH_FLAG, 1.f, 0, RESOURCE_STATE_TRANSITION_MODE_TRANSITION);

    Viewport vp;
    vp.TopLeftX = 0.f;
    vp.TopLeftY = 0.f;
    vp.Width    = (float)RtW;
    vp.Height   = (float)RtH;
    Ctx->SetViewports(1, &vp, (Uint32)RtW, (Uint32)RtH);

    Rect scissor;
    scissor.left   = 0;
    scissor.top    = 0;
    scissor.right  = RtW;
    scissor.bottom = RtH;
    Ctx->SetScissorRects(1, &scissor, (Uint32)RtW, (Uint32)RtH);

    perfSetup.Stop();
    // The Sky clip: the procedural sky replaces the flat clear colour (sun, moon, stars, clouds); it is behind every layer
    DrawSkyBackdrop();
    GpuSub(SparkyPerf::GpuClear); // GPU timing: the clears up to here
    {
        SparkyPerf::Scoped perfLights(SparkyPerf::LightUpload);
        UpdateLights();
    }
    GpuSub(SparkyPerf::GpuLightUpload); // GPU timing: the light constants

    bool depthDirty = false; // meshes (or pictures of the 3D scene) have written depth since the last clear

    // Coplanar pictures of the 3D scene (a video and its text / captions / images, all at the same Z in the scene viewer) would z-fight: every layer builds its own matrix, so the depth
    // values of two layers in the same plane differ by rounding noise and the winner flips from pixel to pixel. Each depth tested layer is therefore pulled a hair toward the camera,
    // more for every depth tested layer drawn before it, so the timeline (painter's) order wins like it does for flat layers. Shifts clip.z by -eps * clip.w (the same shift in NDC depth
    // for orthographic and perspective), far below anything visible, far above the noise. The text passes of one layer share one matrix, so they still tie each other (LESS_EQUAL).
    int depthLayerOrder = 0;
    auto layerDepthNudge = [&](Mat4 m) -> Mat4
    {
        constexpr float kStep     = 4e-6f; // per layer, NDC depth (D32_FLOAT resolves ~6e-8 near 0.9..1)
        constexpr int   kMaxSteps = 256;   // keep the accumulated shift small on a scene with hundreds of layers
        const float     eps       = kStep * (float)std::min(++depthLayerOrder, kMaxSteps);
        for (int r = 0; r < 4; ++r)
            m.m[r * 4 + 2] -= eps * m.m[r * 4 + 3]; // row vectors: column 2 (clip.z) minus eps * column 3 (clip.w)
        return m;
    };
    // The plane of a text layer in canvas pixels: NDC depth z = a * px + b * py + c (NDC depth of a plane is affine in screen space, also in perspective).
    // The text pixel shader evaluates it from SV_Position.xy, so all passes / quads of the layer get bit identical depth (see kTextPS). Returns false when the
    // layer is edge on or not safely in front of the camera; the shader then falls back to interpolated depth. Computed in double from three well spread points.
    auto textDepthPlane = [&](const Mat4& m, float out[4]) -> bool
    {
        out[0] = out[1] = out[2] = out[3] = 0.f;
        if (RtW <= 0 || RtH <= 0)
            return false;
        const double lx[3] = {-0.25, 0.25, -0.25};
        const double ly[3] = {-0.25, -0.25, 0.25};
        double       px[3], py[3], pz[3];
        for (int k = 0; k < 3; ++k)
        {
            double c[4];
            for (int j = 0; j < 4; ++j)
                c[j] = lx[k] * (double)m.m[0 * 4 + j] + ly[k] * (double)m.m[1 * 4 + j] + (double)m.m[3 * 4 + j];
            if (!(c[3] > 1e-6))
                return false;
            const double ndcX = c[0] / c[3], ndcY = c[1] / c[3];
            px[k] = (ndcX * 0.5 + 0.5) * (double)RtW;
            py[k] = (0.5 - ndcY * 0.5) * (double)RtH;
            pz[k] = c[2] / c[3];
        }
        const double d1x = px[1] - px[0], d1y = py[1] - py[0], d1z = pz[1] - pz[0];
        const double d2x = px[2] - px[0], d2y = py[2] - py[0], d2z = pz[2] - pz[0];
        const double det = d1x * d2y - d1y * d2x;
        if (std::fabs(det) < 1e-3) // the three points are (nearly) one line on screen: edge on
            return false;
        const double a = (d1z * d2y - d1y * d2z) / det;
        const double b = (d1x * d2z - d1z * d2x) / det;
        const double c = pz[0] - a * px[0] - b * py[0];
        if (!std::isfinite(a) || !std::isfinite(b) || !std::isfinite(c))
            return false;
        out[0] = (float)a;
        out[1] = (float)b;
        out[2] = (float)c;
        out[3] = 1.f;
        return true;
    };
    IPipelineState* bound = nullptr; // the flat-layer pipeline currently set (null: something else, or nothing)

    // Alpha blended model parts (water, glass) wait here until everything opaque of the same depth span is drawn, then go out farthest first.
    // A span ends where a flat layer follows (it covers the depth buffer anyway) and at the end of the frame.
    std::vector<const DrawCmd*> blended;
    // GPU particle clouds of the 3D scene wait here too: they are see through and depth tested, so they go out after everything opaque of the depth span (and after the blended model parts)
    std::vector<const DrawCmd*> clouds;
    // One full colour draw (recording timed as ColorDrawRecord, a rotating sample also timed on the GPU)
    auto colorDraw = [&](const DrawCmd& dc, const Mat4& cam) -> bool
    {
        const bool sample = sampleNow(colIdx, colTaken);
        if (sample)
            GpuSub(SparkyPerf::GpuColorDraws); // the boundary: everything before this draw
        bool ok;
        {
            SparkyPerf::Scoped perfCol(SparkyPerf::ColorDrawRecord);
            ok = DrawMesh(dc, cam);
        }
        if (ok)
        {
            ++cntColDraws;
            cntColTris += LastDrawTris;
            if (sample)
                GpuSubDraw(SparkyPerf::GpuColorDraws, SparkyPerf::DrawAux(dc.Mesh, 1, drawClass(dc), LastDrawTris));
        }
        return ok;
    };
    auto flushBlended = [&]()
    {
        if (blended.empty() && clouds.empty())
            return;
        auto farness = [&](const DrawCmd* c)
        {
            // Depth the GPU would see for the part's origin: clip.z / clip.w with the mesh camera (bigger = farther)
            const float x = c->Model.m[12], y = c->Model.m[13], z = c->Model.m[14];
            const float cz = x * camera.m[2] + y * camera.m[6] + z * camera.m[10] + camera.m[14];
            const float cw = x * camera.m[3] + y * camera.m[7] + z * camera.m[11] + camera.m[15];
            return std::fabs(cw) > 1e-6f ? cz / cw : cz;
        };
        {
            SparkyPerf::Scoped perfSort(SparkyPerf::BlendedSort);
            std::stable_sort(blended.begin(), blended.end(), [&](const DrawCmd* a, const DrawCmd* b) { return farness(a) > farness(b); });
        }
        for (const DrawCmd* c : blended)
            if (colorDraw(*c, camera))
            {
                depthDirty = true;
                ++cntBlended;
            }
        blended.clear();
        bound = nullptr;
        if (!clouds.empty())
        {
            SparkyPerf::Scoped perfClouds(SparkyPerf::FlatLayerRecord);
            for (const DrawCmd* c : clouds)
                DrawParticleCloud(*c, camera);
            clouds.clear();
            bound = nullptr;
        }
    };

    // Depth of field of the camera (Frame/DepthOfField.cpp): applied ONCE, at the moment the 3D scene is finished and its depth buffer is about to go: before the first flat layer (they
    // cover the depth buffer), before an adjustment layer (it copies the canvas) and at the end of the frame. Flat 2D layers are drawn over the result and stay sharp.
    bool dofDone = false;
    auto applyDof = [&]()
    {
        if (dofDone || !depthDirty || !DofWanted())
            return;
        dofDone = true;
        flushBlended(); // the see through parts and the particles of the 3D scene must be on the canvas first
        if (ApplyDepthOfField(rtv, dsv, vp, scissor))
        {
            bound = nullptr;
            passDone("depth of field");
        }
    };

    // The Sky clip's weather (Frame/SkyWeather.cpp): fog, rain and snow over the 3D scene, applied ONCE at the same moments as the depth of field and BEFORE it (the lens blurs the weather too).
    // `final` = the end of the frame: a scene with no 3D object at all still gets its weather (over everything, flat layers included).
    bool weatherDone = false;
    auto applyWeather = [&](bool final = false)
    {
        if (weatherDone || !WeatherWanted() || (!depthDirty && !final))
            return;
        weatherDone = true;
        flushBlended(); // the see through parts and the particles of the 3D scene must be on the canvas first
        if (ApplyWeather(rtv, dsv, vp, scissor))
        {
            bound = nullptr;
            passDone("sky weather");
        }
    };

    const bool cullDraws = ViewActive && CullDistance > 0.f;

    // Frustum culling (SPARKYEDIT_FRUSTUM_CULL=0 switches it off): a mesh / model draw whose bounding box lies completely outside the camera's left / right / top / bottom planes is skipped in
    // the depth pre pass AND the colour pass (it could not write a pixel). The shadow casters (TLAS) are gathered elsewhere and are NOT culled here: an off screen building still shadows
    // what is on screen. Corner pinned draws and parts without bounds are always drawn.
    static const bool s_frustumCull = GetEnvInt("SPARKYEDIT_FRUSTUM_CULL", 1) != 0;
    uint64_t          cntCulled     = 0;
    auto              frustumCulled = [&](const DrawCmd& dc) -> bool
    {
        if (!s_frustumCull || dc.Mesh < 0)
            return false;
        const MeshData* mp = nullptr;
        if (dc.Mesh < 2)
            mp = &Meshes[dc.Mesh];
        else
        {
            const size_t k = (size_t)(dc.Mesh - 2);
            if (k >= ModelParts.size() || !ModelParts[k].Used)
                return false;
            mp = &ModelParts[k];
        }
        return DrawOutsideFrustum(dc, *mp, camera);
    };

    // Depth pre pass of a run of consecutive mesh / model draws (up to the next flat layer, which would throw the depth away anyway): depth + alpha test only. The full draws
    // that follow then pass the depth test only where they are the visible fragment, so the ray query shader is not run for anything hidden behind something else.
    const bool            prepassOn = (RtMode >= 7 && (RtActiveFrame || RtBulbBits != 0)) || CostPrepassOnly; // the pre pass saves the receivers' ray queries for bulbs as well (CostPrepassOnly: the A/B probe's "pre pass only" state)
    const DrawCmd* const  drawsEnd  = Draws.data() + Draws.size();
    const DrawCmd*        preEnd    = nullptr;
    // Isolated 3D objects with effects or blend modes are deferred to the end of their 3D depth span so background/enclosing geometry (e.g. a room) renders into CanvasRT and CanvasDS first.
    // The depth prepass skips them, so neither CanvasDS nor MaskTex holds their sharp un-effected silhouette before the scene draws.
    auto isoBlockEnd = [&](const DrawCmd* begin) -> const DrawCmd*
    {
        if (ViewActive)
            return nullptr;
        for (const DrawCmd* x = begin + 1; x != drawsEnd; ++x)
        {
            if (x->IsIsoEnd)
                return (x->FxCount > 0 || x->Blend > 0) ? x : nullptr;
            if (x->IsIsoBegin)
                break;
        }
        return nullptr;
    };
    auto prepass = [&](const DrawCmd* from) -> const DrawCmd*
    {
        const DrawCmd* e = from;
        bool           any = false;
        GpuSub(SparkyPerf::GpuColorDraws); // GPU timing: the colour draws recorded before this run
        {
        SparkyPerf::Scoped perfPre(SparkyPerf::PrepassRecord);
        PrepassNow       = true;
        ++cntPreRuns;
        bool skipOwnDepth = false;
        for (; e != drawsEnd && (e->Mesh >= 0 || e->IsIsoBegin || e->IsIsoEnd); ++e) // the markers of an isolated 3D object do not end a run: the pre pass only writes depth, into the canvas' own depth buffer
        {
            if (e->IsIsoBegin)
            {
                skipOwnDepth = isoBlockEnd(e) != nullptr;
                continue;
            }
            if (e->IsIsoEnd)
            {
                skipOwnDepth = false;
                continue;
            }
            if (e->Mesh < 0)
                continue;
            if (skipOwnDepth)
                continue; // deferred isolated object: its depth is merged only after its effects finish
            if (cullDraws && DrawBeyondDistance(*e, ViewEye, CullDistance))
                continue;
            if (frustumCulled(*e))
                continue; // counted once, in the colour loop below
            if (IsBlendedModel(*e) || e->Opacity < 0.999f) // see through: not a depth occluder
                continue;
            const bool sample = sampleNow(preIdx, preTaken);
            if (sample)
                GpuSub(SparkyPerf::GpuPrepass); // the boundary: everything before this draw
            if (DrawMesh(*e, camera))
            {
                depthDirty = true;
                any        = true;
                ++cntPreDraws;
                cntPreTris += LastDrawTris;
                if (LastDrawPosStream)
                    ++cntPrePos;
                if (sample)
                    GpuSubDraw(SparkyPerf::GpuPrepass, SparkyPerf::DrawAux(e->Mesh, 0, drawClass(*e), LastDrawTris));
            }
        }
        PrepassNow = false;
        PrepassRan = any;
        }
        GpuSub(SparkyPerf::GpuPrepass);
        passDone("depth pre pass");
        // The shadow mask: the sun's rays traced for what the pre pass left visible, so the full draws below only read one texel (RtMode 10..15)
        MaskLive = false;
        if (any && MaskModeOn())
        {
            g_stage = "RunMaskPass";
            maskTried = true;
            maskRan   = RunMaskPass(camera, rtv, dsv);
            passDone("shadow mask pass");
        }
        g_stage = "mesh draws";
        bound = nullptr;
        return e;
    };

    // Starts the depth pre pass (and the shadow mask) of the run of mesh draws that `d` begins, unless an earlier one already covers it
    auto ensurePrepass = [&](const DrawCmd& d)
    {
        if (!prepassOn || !(preEnd == nullptr || &d >= preEnd))
            return;
        if (bgReuseMask && MaskModeOn() && MaskTex)
        {
            // Reuse the background preview's existing shadow mask without running the depth prepass or raytrace pass this frame
            const DrawCmd* e = &d;
            for (; e != drawsEnd && (e->Mesh >= 0 || e->IsIsoBegin || e->IsIsoEnd); ++e) {}
            preEnd         = e;
            PrepassRan     = false;
            MaskLive       = true;
            MaskHistSerial = MaskFrameSerial;
        }
        else
        {
            g_stage = "depth pre pass";
            preEnd  = prepass(&d);
        }
    };

    // BLEND MODES (SR_SetLastDrawBlend): a flat / 3D picture or text layer with a blend mode is drawn ALONE into the isolate target instead of the canvas, and the next iteration (or the end of the frame) mixes
    // it into the canvas (Frame/BlendComposite.cpp). armBlend runs at the point where the layer is about to be drawn (after the 3D scene's see through parts are on the canvas and any depth clear / depth of field has
    // happened, which all work on the canvas). Without a usable pipeline, in the scene view and inside an isolated object it does nothing: the layer is drawn Normal.
    const DrawCmd* blendOn = nullptr;
    bool           matteActive   = false;
    bool           matteCaptured = false;
    auto armMatte = [&](const DrawCmd& dc) -> bool
    {
        if (dc.MatteRole != 1 || ViewActive || !EnsurePair())
            return false;
        flushBlended();
        rtv = (PairMS[1] ? PairMS[1] : PairRT[1])->GetDefaultView(TEXTURE_VIEW_RENDER_TARGET);
        Ctx->SetRenderTargets(1, &rtv, dsv, RESOURCE_STATE_TRANSITION_MODE_TRANSITION);
        const float transparent[] = {0.f, 0.f, 0.f, 0.f};
        Ctx->ClearRenderTarget(rtv, transparent, RESOURCE_STATE_TRANSITION_MODE_TRANSITION);
        Ctx->SetViewports(1, &vp, (Uint32)RtW, (Uint32)RtH);
        Ctx->SetScissorRects(1, &scissor, (Uint32)RtW, (Uint32)RtH);
        bound       = nullptr;
        matteActive = true;
        return true;
    };
    auto finishMatte = [&]()
    {
        if (!matteActive)
            return;
        matteActive = false;
        if (PairMS[1])
        {
            Ctx->SetRenderTargets(0, nullptr, nullptr, RESOURCE_STATE_TRANSITION_MODE_TRANSITION);
            ResolveTextureSubresourceAttribs ra;
            ra.SrcTextureTransitionMode = RESOURCE_STATE_TRANSITION_MODE_TRANSITION;
            ra.DstTextureTransitionMode = RESOURCE_STATE_TRANSITION_MODE_TRANSITION;
            Ctx->ResolveTextureSubresource(PairMS[1], PairRT[1], ra);
        }
        rtv = mainRtv;
        Ctx->SetRenderTargets(1, &rtv, dsv, RESOURCE_STATE_TRANSITION_MODE_TRANSITION);
        Ctx->SetViewports(1, &vp, (Uint32)RtW, (Uint32)RtH);
        Ctx->SetScissorRects(1, &scissor, (Uint32)RtW, (Uint32)RtH);
        bound         = nullptr;
        matteCaptured = true;
    };
    auto armBlend = [&](const DrawCmd& dc)
    {
        if (blendOn || (dc.Blend <= 0 && dc.MatteMode <= 0) || ViewActive)
            return;
        if (!EnsureBlend() || !EnsureAdjust() || !EnsureIsolate())
            return;
        flushBlended();
        rtv = (IsoMS ? IsoMS : IsoRT)->GetDefaultView(TEXTURE_VIEW_RENDER_TARGET);
        Ctx->SetRenderTargets(1, &rtv, dsv, RESOURCE_STATE_TRANSITION_MODE_TRANSITION);
        const float transparent[] = {0.f, 0.f, 0.f, 0.f};
        Ctx->ClearRenderTarget(rtv, transparent, RESOURCE_STATE_TRANSITION_MODE_TRANSITION); // the depth buffer is NOT cleared: it is the canvas'
        Ctx->SetViewports(1, &vp, (Uint32)RtW, (Uint32)RtH);
        Ctx->SetScissorRects(1, &scissor, (Uint32)RtW, (Uint32)RtH);
        bound   = nullptr;
        blendOn = &dc;
    };
    auto finishBlend = [&]()
    {
        if (!blendOn)
            return;
        const int mode      = blendOn->Blend;
        const int matteMode = blendOn->MatteMode;
        const bool hasMatte = matteCaptured;
        blendOn             = nullptr;
        matteCaptured       = false;
        rtv                 = mainRtv;
        if (!CompositeBlend(mode, matteMode, hasMatte, mainRtv, dsv, vp, scissor)) // cannot happen after armBlend succeeded; the canvas must be the target again either way
            Ctx->SetRenderTargets(1, &rtv, dsv, RESOURCE_STATE_TRANSITION_MODE_TRANSITION);
        bound = nullptr;
        passDone("blend mode composite");
    };

    // PAIR TRANSITIONS (Stage 03, SR_SetLastDrawPairTransition): the two clips of a pair are drawn ALONE into PairMS / PairRT (the role targets) instead of the canvas; when the next draw is not the pair's
    // other clip (or the frame ends) finishPair resolves them and runs the transition's pair shader over the whole canvas (Frame/PairComposite.cpp). The clips are queued back to back, so the composite lands
    // at the stack position of the arriving clip. A role that cannot be used (depth tested layer, scene view, switch off, no targets) is drawn plain and fades like a cross dissolve.
    static const bool pairSwitchOn = []() {
        char        buf[16] = {};
        const DWORD n       = GetEnvironmentVariableA("SPARKYEDIT_FX_PAIR", buf, (DWORD)sizeof(buf));
        if (n == 0 || n >= sizeof(buf))
            return true;
        return !(_stricmp(buf, "off") == 0 || _stricmp(buf, "0") == 0 || _stricmp(buf, "false") == 0);
    }();
    struct PairLive
    {
        bool           On   = false;
        int            Id   = 0;
        int            Mask = 0; // bit 0 = the leaving clip was drawn, bit 1 = the arriving clip
        const DrawCmd* Cmd  = nullptr;
    } pair;
    auto finishPair = [&]()
    {
        if (!pair.On)
            return;
        pair.On = false;
        rtv     = mainRtv;
        if (!pair.Cmd || !CompositePair(pair.Mask, *pair.Cmd, mainRtv, dsv, vp, scissor)) // cannot happen after a role was drawn; the canvas must be the target again either way
            Ctx->SetRenderTargets(1, &rtv, dsv, RESOURCE_STATE_TRANSITION_MODE_TRANSITION);
        bound = nullptr;
        passDone("pair transition composite");
    };

    struct IsoRange
    {
        size_t Begin;
        size_t End;
    };
    std::vector<IsoRange> isoQueue;

    auto mergeIsoDepth = [&](ITexture* alphaTex)
    {
        if (!alphaTex)
            return;
        IPipelineState*         mergePso = nullptr;
        IShaderResourceBinding* mergeSrb = nullptr;
        if (!SparkyEnsureIsoDepthMerge(*this, mergePso, mergeSrb, alphaTex))
            return;
        Ctx->SetRenderTargets(0, nullptr, dsv, RESOURCE_STATE_TRANSITION_MODE_TRANSITION);
        Ctx->SetViewports(1, &vp, (Uint32)RtW, (Uint32)RtH);
        {
            MapHelper<Consts> cb(Ctx, IsoCb, MAP_WRITE, MAP_FLAG_DISCARD);
            std::memset(cb.operator->(), 0, sizeof(Consts));
            const Mat4 full = Scale(2.f, 2.f, 1.f);
            std::memcpy(cb->Mvp, full.m, sizeof(cb->Mvp));
            cb->Mode[3] = 0.85f; // only substantially opaque pixels replace background depth (keeps DoF / fog smooth behind translucent blur/glow/cutout)
        }
        Ctx->SetPipelineState(mergePso);
        Ctx->CommitShaderResources(mergeSrb, RESOURCE_STATE_TRANSITION_MODE_TRANSITION);
        DrawAttribs mda;
        mda.NumVertices = 6;
        Ctx->Draw(mda);
        Ctx->SetRenderTargets(1, &rtv, dsv, RESOURCE_STATE_TRANSITION_MODE_TRANSITION);
        Ctx->SetViewports(1, &vp, (Uint32)RtW, (Uint32)RtH);
        Ctx->SetScissorRects(1, &scissor, (Uint32)RtW, (Uint32)RtH);
        bound = nullptr;
    };

    auto flushIso = [&]()
    {
        if (isoQueue.empty())
            return;
        flushBlended();
        const bool savedMask = MaskLive;
        MaskLive             = false;

        for (size_t qi = 0; qi < isoQueue.size(); ++qi)
        {
            const IsoRange   rng    = isoQueue[qi];
            const DrawCmd&   endCmd = Draws[rng.End];
            FxMask           isoKept;
            InlineChain      ic;
            const bool       isoMp    = endCmd.FxCount > 0 && InlineChainWanted(endCmd, PlanSource::Isolate, ic);
            IPipelineState*  isoPso   = (!isoMp && ic.OnePass) ? GetOnePassPso(endCmd.FxIds, endCmd.FxCount, &isoKept, false) : nullptr;
            const bool       isoFx    = isoMp || (isoPso && !isoKept.none());
            const bool       isoBlend = endCmd.Blend > 0 && EnsureBlend() && EnsureAdjust();
            if ((!isoFx && !isoBlend) || !EnsureIsolate())
                continue;

            ITextureView* isoDsv   = dsv;
            bool          hasIsoDs = false;
            if (EnsureIsoDepth())
            {
                Ctx->SetRenderTargets(0, nullptr, nullptr, RESOURCE_STATE_TRANSITION_MODE_TRANSITION);
                CopyTextureAttribs dca;
                dca.pSrcTexture              = CanvasDS;
                dca.pDstTexture              = IsoDS;
                dca.SrcTextureTransitionMode = RESOURCE_STATE_TRANSITION_MODE_TRANSITION;
                dca.DstTextureTransitionMode = RESOURCE_STATE_TRANSITION_MODE_TRANSITION;
                Ctx->CopyTexture(dca);
                isoDsv   = IsoDS->GetDefaultView(TEXTURE_VIEW_DEPTH_STENCIL);
                hasIsoDs = isoDsv != nullptr;
                if (!hasIsoDs)
                    isoDsv = dsv;
            }

            rtv = (IsoMS ? IsoMS : IsoRT)->GetDefaultView(TEXTURE_VIEW_RENDER_TARGET);
            Ctx->SetRenderTargets(1, &rtv, isoDsv, RESOURCE_STATE_TRANSITION_MODE_TRANSITION);
            const float transparent[] = {0.f, 0.f, 0.f, 0.f};
            Ctx->ClearRenderTarget(rtv, transparent, RESOURCE_STATE_TRANSITION_MODE_TRANSITION);
            Ctx->SetViewports(1, &vp, (Uint32)RtW, (Uint32)RtH);
            Ctx->SetScissorRects(1, &scissor, (Uint32)RtW, (Uint32)RtH);
            bound = nullptr;

            for (size_t k = rng.Begin + 1; k < rng.End; ++k)
            {
                const DrawCmd& m = Draws[k];
                if (m.Mesh >= 0)
                {
                    if (cullDraws && DrawBeyondDistance(m, ViewEye, CullDistance))
                        continue;
                    if (frustumCulled(m))
                    {
                        ++cntCulled;
                        continue;
                    }
                    if (IsBlendedModel(m))
                    {
                        blended.push_back(&m);
                        continue;
                    }
                    if (colorDraw(m, camera))
                    {
                        depthDirty = true;
                        bound      = nullptr;
                    }
                    continue;
                }
                if (m.IsParticles)
                {
                    if (ParticlesReady && m.PartCount > 0)
                        clouds.push_back(&m);
                    continue;
                }
            }

            flushBlended();

            const bool needDepthUpdate = hasIsoDs && CanvasDsReadable && (qi + 1 < isoQueue.size() || DofWanted() || WeatherWanted());

            if (endCmd.Blend > 0 && !isoMp && (!isoPso || isoKept.none()))
            {
                rtv = mainRtv;
                if (CompositeBlend(endCmd.Blend, 0, false, mainRtv, dsv, vp, scissor))
                {
                    bound = nullptr;
                    passDone("blend mode composite (3D object)");
                    if (needDepthUpdate)
                        mergeIsoDepth(IsoRT.RawPtr());
                    continue;
                }
                Ctx->SetRenderTargets(1, &rtv, dsv, RESOURCE_STATE_TRANSITION_MODE_TRANSITION);
                Ctx->SetViewports(1, &vp, (Uint32)RtW, (Uint32)RtH);
                Ctx->SetScissorRects(1, &scissor, (Uint32)RtW, (Uint32)RtH);
                bound = nullptr;
                continue;
            }

            Ctx->SetRenderTargets(0, nullptr, nullptr, RESOURCE_STATE_TRANSITION_MODE_TRANSITION);
            if (IsoMS)
            {
                ResolveTextureSubresourceAttribs ra;
                ra.SrcTextureTransitionMode = RESOURCE_STATE_TRANSITION_MODE_TRANSITION;
                ra.DstTextureTransitionMode = RESOURCE_STATE_TRANSITION_MODE_TRANSITION;
                Ctx->ResolveTextureSubresource(IsoMS, IsoRT, ra);
            }

            bool mpOk = false;
            if (isoMp)
            {
                GpuSub(SparkyPerf::GpuColorDraws);
                mpOk = InlineChainRun(endCmd, PlanSource::Isolate, IsoSrb.RawPtr(), -1.f, IsoCb.RawPtr(), ic);
                if (mpOk)
                {
                    isoPso  = ic.Pso;
                    isoKept = ic.Kept;
                }
            }

            if (!isoPso || (isoKept.none() && !(mpOk && ic.Present)))
            {
                rtv = mainRtv;
                Ctx->SetRenderTargets(1, &rtv, dsv, RESOURCE_STATE_TRANSITION_MODE_TRANSITION);
                Ctx->SetViewports(1, &vp, (Uint32)RtW, (Uint32)RtH);
                Ctx->SetScissorRects(1, &scissor, (Uint32)RtW, (Uint32)RtH);
                bound = nullptr;
                if (mpOk)
                    InlineChainEnd(ic);
                DiagInlineLayer(endCmd, rng.End, PlanSource::Isolate, ic, (int)FxLayerCount++, 0.f);
                continue;
            }

            SparkyPerf::Scoped perfFlat(SparkyPerf::FlatLayerRecord);
            ++cntFlat;
            int order[kMaxFx];
            int orderN = 0;
            if (mpOk)
            {
                for (size_t k = 0; k < ic.Fx.size() && orderN < kMaxFx; ++k)
                {
                    if (ic.Kept.test(k))
                        order[orderN++] = ic.Fx[k];
                }
            }
            else
            {
                for (int e = 0; e < endCmd.FxCount && e < kMaxFx; ++e)
                {
                    if (isoKept.test((size_t)e))
                        order[orderN++] = e;
                }
            }

            bool lastTouchesAlpha = false;
            if (!(mpOk && ic.Present))
            {
                for (int s = 0; s < orderN; ++s)
                {
                    auto it = ShaderEffects.find(endCmd.FxIds[order[s]]);
                    if (it != ShaderEffects.end() && !it->second.Failed && (it->second.SamplesInput || it->second.CutsPixels))
                    {
                        lastTouchesAlpha = true;
                        break;
                    }
                }
            }

            IPipelineState*         drawPso   = isoPso;
            IShaderResourceBinding* drawSrb   = mpOk ? ic.Srb : IsoSrb.RawPtr();
            float                   drawMode0 = mpOk ? ic.Layout : -1.f;
            ITexture*               alphaTex  = mpOk ? ic.FinalTex : IsoRT.RawPtr();
            int                     offPool   = -1;

            if (needDepthUpdate && lastTouchesAlpha && orderN > 0)
            {
                std::vector<int> finalIds((size_t)orderN);
                for (int s = 0; s < orderN; ++s)
                    finalIds[(size_t)s] = endCmd.FxIds[order[s]];
                FxMask          offKept;
                IPipelineState* offPso = GetPassPso(finalIds.data(), orderN, 0, &offKept);
                if (offPso && !offKept.none())
                {
                    offPool                        = AcquirePoolTex(RtW, RtH);
                    IShaderResourceBinding* offSrb = (offPool >= 0) ? PoolSrbCb(offPool, IsoCb.RawPtr()) : nullptr;
                    if (offPool >= 0 && offSrb)
                    {
                        ITextureView* ptv = TexPool[(size_t)offPool].Tex->GetDefaultView(TEXTURE_VIEW_RENDER_TARGET);
                        Ctx->SetRenderTargets(1, &ptv, nullptr, RESOURCE_STATE_TRANSITION_MODE_TRANSITION);
                        Viewport pvp;
                        pvp.TopLeftX = 0.f;
                        pvp.TopLeftY = 0.f;
                        pvp.Width    = (float)RtW;
                        pvp.Height   = (float)RtH;
                        Ctx->SetViewports(1, &pvp, (Uint32)RtW, (Uint32)RtH);
                        int offExtIdx[kMaxFx]; // chain index per shader slot (extended parameters)
                        int offExtN = 0;
                        {
                            MapHelper<Consts> cb(Ctx, IsoCb, MAP_WRITE, MAP_FLAG_DISCARD);
                            std::memset(cb.operator->(), 0, sizeof(Consts));
                            const Mat4 full = Scale(2.f, 2.f, 1.f);
                            std::memcpy(cb->Mvp, full.m, sizeof(cb->Mvp));
                            cb->Mode[0] = drawMode0;
                            cb->Mode[1] = 0.f;
                            cb->Mode[2] = 1.f;
                            cb->Mode[3] = 0.f;
                            cb->TIn[0] = cb->TIn[1] = cb->TIn[2] = cb->TIn[3] = 1.f;
                            int slot = 0;
                            for (int s = 0; s < orderN; ++s)
                            {
                                if (!offKept.test((size_t)s))
                                    continue;
                                for (int k = 0; k < kFxFloats; ++k)
                                    cb->FxP[slot][k] = endCmd.FxParams[order[s]][k];
                                offExtIdx[slot] = order[s];
                                ++slot;
                                offExtN = slot;
                            }
                            cb->FxIn[0] = endCmd.FxTime;
                            cb->FxIn[1] = endCmd.FxAspect;
                            if (endCmd.FxMasks)
                            {
                                int mslot = 0;
                                for (int s = 0; s < orderN; ++s)
                                {
                                    if (!offKept.test((size_t)s))
                                        continue;
                                    for (int k = 0; k < kMaskFloats; ++k)
                                        cb->FxM[mslot][k] = endCmd.FxMasks->M[order[s]][k];
                                    ++mslot;
                                }
                                std::memcpy(cb->FxPts, endCmd.FxMasks->Pts, (size_t)std::min(endCmd.FxMasks->PointCount, kMaskPoolPoints) * 2 * sizeof(float));
                            }
                        }
                        Ctx->SetPipelineState(offPso);
                        UploadFxExt(endCmd, offExtIdx, offExtN);
                        Ctx->CommitShaderResources(drawSrb, RESOURCE_STATE_TRANSITION_MODE_TRANSITION);
                        DrawAttribs pda;
                        pda.NumVertices = 6;
                        Ctx->Draw(pda);

                        drawPso   = Pso.RawPtr();
                        drawSrb   = offSrb;
                        drawMode0 = -1.f;
                        alphaTex  = TexPool[(size_t)offPool].Tex.RawPtr();
                        orderN    = 0;
                    }
                    else if (offPool >= 0)
                    {
                        TexPool[(size_t)offPool].Busy = false;
                        offPool                       = -1;
                    }
                }
            }

            rtv = mainRtv;
            Ctx->SetRenderTargets(1, &rtv, dsv, RESOURCE_STATE_TRANSITION_MODE_TRANSITION);
            Ctx->SetViewports(1, &vp, (Uint32)RtW, (Uint32)RtH);
            Ctx->SetScissorRects(1, &scissor, (Uint32)RtW, (Uint32)RtH);
            bound = nullptr;

            Ctx->SetPipelineState(drawPso);
            {
                MapHelper<Consts> cb(Ctx, IsoCb, MAP_WRITE, MAP_FLAG_DISCARD);
                std::memset(cb.operator->(), 0, sizeof(Consts));
                const Mat4 full = Scale(2.f, 2.f, 1.f);
                std::memcpy(cb->Mvp, full.m, sizeof(cb->Mvp));
                cb->Mode[0] = drawMode0;
                cb->Mode[1] = 0.f;
                cb->Mode[2] = 1.f;
                cb->Mode[3] = 0.f;
                if (mpOk || offPool >= 0)
                {
                    cb->TIn[0] = cb->TIn[1] = cb->TIn[2] = cb->TIn[3] = 1.f;
                }
                for (int slot = 0; slot < orderN; ++slot)
                {
                    for (int k = 0; k < kFxFloats; ++k)
                        cb->FxP[slot][k] = endCmd.FxParams[order[slot]][k];
                }
                cb->FxIn[0] = endCmd.FxTime;
                cb->FxIn[1] = endCmd.FxAspect;
                if (orderN > 0 && endCmd.FxMasks)
                {
                    for (int mslot = 0; mslot < orderN; ++mslot)
                    {
                        for (int k = 0; k < kMaskFloats; ++k)
                            cb->FxM[mslot][k] = endCmd.FxMasks->M[order[mslot]][k];
                    }
                    std::memcpy(cb->FxPts, endCmd.FxMasks->Pts, (size_t)std::min(endCmd.FxMasks->PointCount, kMaskPoolPoints) * 2 * sizeof(float));
                }
            }
            UploadFxExt(endCmd, order, orderN);
            Ctx->CommitShaderResources(drawSrb, RESOURCE_STATE_TRANSITION_MODE_TRANSITION);
            DrawAttribs da;
            da.NumVertices = 6;
            Ctx->Draw(da);
            {
                const int isoOrd = (int)FxLayerCount++;
                GpuSub(SparkyPerf::GpuFlatFx0 + (isoOrd < 3 ? isoOrd : 3));
                FxCoverPixels += (uint64_t)CanvasW * (uint64_t)CanvasH;
                DiagInlineLayer(endCmd, rng.End, PlanSource::Isolate, ic, isoOrd, (float)CanvasW * (float)CanvasH);
            }

            if (needDepthUpdate && alphaTex)
                mergeIsoDepth(alphaTex);

            if (offPool >= 0)
                TexPool[(size_t)offPool].Busy = false;
            if (mpOk)
                InlineChainEnd(ic);
        }

        isoQueue.clear();
        MaskLive = savedMask;
        rtv      = mainRtv;
        bound    = nullptr;
    };

    auto flushSpan3D = [&]()
    {
        flushBlended();
        flushIso();
    };

    const Mat4 savedMainCamera = camera;
    for (size_t drawIndex = 0; drawIndex < Draws.size(); ++drawIndex)
    {
        const DrawCmd& d = Draws[drawIndex];
        finishMatte();
        finishBlend(); // the layer of the previous iteration is complete: mix it into the canvas before anything else is drawn
        if (pair.On && !(d.PairRole >= 0 && d.PairId == pair.Id && d.Mesh < 0))
            finishPair(); // the pair is complete (or its partner is missing): run the pair shader before anything else is drawn

        // ISOLATED 3D OBJECT (SR_BeginIsolate ... SR_EndIsolate), e.g. a cube or model with shader effects or a blend mode. Deferred to the end of its 3D depth span (flushIso) so background/enclosing
        // geometry renders into CanvasRT and CanvasDS first; when effects are still compiling or unusable it falls back to plain inline drawing without prepass shadow-mask contamination.
        if (d.IsIsoBegin)
        {
            if (ViewActive)
                continue;
            const DrawCmd* isoEnd = isoBlockEnd(&d);
            if (!isoEnd)
                continue;
            FxMask          isoKept;
            InlineChain     isoProbe;
            const bool      isoMp    = isoEnd->FxCount > 0 && InlineChainWanted(*isoEnd, PlanSource::Isolate, isoProbe);
            IPipelineState* isoPso   = (!isoMp && isoProbe.OnePass) ? GetOnePassPso(isoEnd->FxIds, isoEnd->FxCount, &isoKept, false) : nullptr;
            const bool      isoFx    = isoMp || (isoPso && !isoKept.none());
            const bool      isoBlend = isoEnd->Blend > 0 && EnsureBlend() && EnsureAdjust();
            if ((isoFx || isoBlend) && EnsureIsolate())
            {
                const size_t endIndex = (size_t)(isoEnd - Draws.data());
                isoQueue.push_back({drawIndex, endIndex});
                drawIndex = endIndex;
                continue;
            }
            if (drawIndex + 1 < Draws.size() && Draws[drawIndex + 1].Mesh >= 0)
                ensurePrepass(Draws[drawIndex + 1]);
            isoPlainMaskSaved = MaskLive ? 1 : 0;
            MaskLive          = false;
            continue;
        }
        if (d.IsIsoEnd)
        {
            if (isoPlainMaskSaved >= 0)
            {
                MaskLive          = isoPlainMaskSaved != 0;
                isoPlainMaskSaved = -1;
            }
            continue;
        }

        // Stage 11 (3D scene transition block): switches to the transition's private perspective camera and optional studio lighting rig, clears depth, and restores the main canvas state at IsSceneEnd.
        if (d.IsSceneBegin)
        {
            flushSpan3D();
            camera           = d.SceneCamera;
            SceneBlockActive = true;
            std::memcpy(SceneBlockEye, d.SceneEye, sizeof(SceneBlockEye));
            if (d.SceneLightsIndex >= 0 && (size_t)d.SceneLightsIndex < FrameSceneLights.size())
            {
                const SceneBlockLights& sl = FrameSceneLights[(size_t)d.SceneLightsIndex];
                UpdateLightsCustom(sl.Ambient, sl.Lights);
            }
            Ctx->ClearDepthStencil(dsv, CLEAR_DEPTH_FLAG, 1.f, 0, RESOURCE_STATE_TRANSITION_MODE_TRANSITION);
            depthDirty = false;
            preEnd     = nullptr;
            PrepassRan = false;
            MaskLive   = false;
            bound      = nullptr;
            continue;
        }
        if (d.IsSceneEnd)
        {
            flushSpan3D();
            camera           = savedMainCamera;
            SceneBlockActive = false;
            SceneRoleMask    = 0;
            UpdateLights();
            Ctx->ClearDepthStencil(dsv, CLEAR_DEPTH_FLAG, 1.f, 0, RESOURCE_STATE_TRANSITION_MODE_TRANSITION);
            depthDirty = false;
            preEnd     = nullptr;
            PrepassRan = false;
            MaskLive   = false;
            bound      = nullptr;
            continue;
        }

        if (d.Mesh >= 0)
        {
            if (cullDraws && DrawBeyondDistance(d, ViewEye, CullDistance))
                continue; // entirely beyond the culling distance
            if (frustumCulled(d))
            {
                ++cntCulled;
                continue; // entirely outside the view: neither the pre pass (it skips it too) nor the colour pass can write a pixel
            }
            if (IsBlendedModel(d))
            {
                blended.push_back(&d);
                continue;
            }
            ensurePrepass(d);
            if (colorDraw(d, camera))
            {
                depthDirty = true;
                bound      = nullptr;
            }
            continue;
        }

        // GPU particle cloud (SR_AddParticles): queued for the end of the depth span, see flushBlended
        if (d.IsParticles)
        {
            if (ParticlesReady && d.PartCount > 0)
                clouds.push_back(&d);
            continue;
        }

        // ADJUSTMENT LAYER (SR_AddAdjustment): what is on the canvas right now (the whole 3D scene and every 2D layer queued before this one) goes through the layer's effect chain.
        // The canvas is snapshotted (MSAA resolved first, the multisampled target keeps its samples), then a full screen quad reads the snapshot with the chain's pixel shader and is blended back over
        // the canvas by the layer's opacity (1 = it replaces the picture). Layers queued after it are drawn over the result as usual.
        if (d.IsAdjust)
        {
            if (ViewActive || d.FxCount <= 0)
                continue; // the scene view shows the world, not the picture; and without an effect there is nothing to apply

            // A chain of two or more passes runs as passes (Frame/InlinePasses.cpp); a plan with ONE pass is drawn with that pass's pipeline
            InlineChain     ic;
            const bool      mpWanted = InlineChainWanted(d, PlanSource::Adjust, ic);
            FxMask          fxKept;
            IPipelineState* fp = nullptr;
            if (!mpWanted)
            {
                if (!ic.OnePass)
                    continue; // compiling in the background, no usable effect, or a reason in ic.Why: the layer does nothing for now (no slower shader is ever the stand in)
                fp = GetOnePassPso(d.FxIds, d.FxCount, &fxKept, false);
                if (!fp || fxKept.none())
                    continue; // an effect that does not compile is left out (SR_GetEffectError says why); with none left the layer does nothing
            }
            if (!EnsureAdjust())
                continue;

            flushSpan3D(); // see through model parts, particles and isolated 3D objects of the 3D scene must be on the canvas before it is copied
            applyWeather(); // ... and with the weather the Sky clip makes
            applyDof();     // the 3D scene is finished: the adjustment layer must see it with its depth of field

            {
                SparkyPerf::Scoped perfFlat(SparkyPerf::FlatLayerRecord);
                ++cntFlat;
                GpuSub(SparkyPerf::GpuColorDraws); // what was drawn before this layer is closed; the layer's own passes are timed one by one below
                const size_t adjDi = (size_t)(&d - Draws.data());

                // Unbind first: the canvas is about to be read, and binding it again afterwards makes Diligent put it back into the render target state
                Ctx->SetRenderTargets(0, nullptr, nullptr, RESOURCE_STATE_TRANSITION_MODE_TRANSITION);
                if (CanvasMS)
                {
                    ResolveTextureSubresourceAttribs ra;
                    ra.SrcTextureTransitionMode = RESOURCE_STATE_TRANSITION_MODE_TRANSITION;
                    ra.DstTextureTransitionMode = RESOURCE_STATE_TRANSITION_MODE_TRANSITION;
                    Ctx->ResolveTextureSubresource(CanvasMS, CanvasRT, ra);
                }
                CopyTextureAttribs ca;
                ca.pSrcTexture              = CanvasRT;
                ca.pDstTexture              = AdjSnap;
                ca.SrcTextureTransitionMode = RESOURCE_STATE_TRANSITION_MODE_TRANSITION;
                ca.DstTextureTransitionMode = RESOURCE_STATE_TRANSITION_MODE_TRANSITION;
                Ctx->CopyTexture(ca);

                // Stage 5: every pass but the last one, from the snapshot (a plain BGRA picture with no alpha of its own) into pool textures. The canvas is unbound until here, as the snapshot copy needs.
                bool mpOk = false;
                if (mpWanted)
                {
                    mpOk = InlineChainRun(d, PlanSource::Adjust, AdjSrb.RawPtr(), (float)SR_BGRA, AdjCb.RawPtr(), ic);
                    if (mpOk)
                    {
                        fp     = ic.Pso;
                        fxKept = ic.Kept;
                    }
                    // else: a pass texture could not be made (named in ic.Why, printed by the report): the layer does nothing this frame (never happens unless the GPU is out of memory)
                }

                Ctx->SetRenderTargets(1, &rtv, dsv, RESOURCE_STATE_TRANSITION_MODE_TRANSITION);
                Ctx->SetViewports(1, &vp, (Uint32)RtW, (Uint32)RtH);
                Ctx->SetScissorRects(1, &scissor, (Uint32)RtW, (Uint32)RtH);
                bound = nullptr;

                if (!fp)
                {
                    DiagInlineLayer(d, adjDi, PlanSource::Adjust, ic, (int)FxLayerCount++, 0.f);
                    continue; // nothing usable is left in the chain: the layer does nothing
                }

                // the chain indices of the effects this draw runs, in the order of its pipeline (slot k of the constants = order[k])
                int order[kMaxFx];
                int orderN = 0;
                if (mpOk)
                {
                    for (size_t k = 0; k < ic.Fx.size() && orderN < kMaxFx; ++k)
                    {
                        if (ic.Kept.test(k))
                            order[orderN++] = ic.Fx[k];
                    }
                }
                else
                {
                    for (int e = 0; e < d.FxCount && e < kMaxFx; ++e)
                    {
                        if (fxKept.test((size_t)e))
                            order[orderN++] = e;
                    }
                }

                Ctx->SetPipelineState(fp);
                {
                    MapHelper<Consts> cb(Ctx, AdjCb, MAP_WRITE, MAP_FLAG_DISCARD);
                    std::memset(cb.operator->(), 0, sizeof(Consts));
                    const Mat4 full = Scale(2.f, 2.f, 1.f); // the unit quad of kVS over the whole render target
                    std::memcpy(cb->Mvp, full.m, sizeof(cb->Mvp));
                    cb->Mode[0] = mpOk ? ic.Layout : (float)SR_BGRA; // the snapshot is a plain BGRA picture with no alpha of its own (Fetch gives alpha 1); a pass texture is premultiplied
                    cb->Mode[1] = 0.f;
                    cb->Mode[2] = d.Opacity;
                    cb->Mode[3] = 0.f;
                    if (mpOk)
                    {
                        cb->TIn[0] = cb->TIn[1] = cb->TIn[2] = cb->TIn[3] = 1.f;
                    }
                    for (int slot = 0; slot < orderN; ++slot)
                    {
                        for (int k = 0; k < kFxFloats; ++k)
                            cb->FxP[slot][k] = d.FxParams[order[slot]][k];
                    }
                    cb->FxIn[0] = d.FxTime;
                    cb->FxIn[1] = d.FxAspect;
                    if (d.FxMasks)
                    {
                        for (int mslot = 0; mslot < orderN; ++mslot)
                        {
                            for (int k = 0; k < kMaskFloats; ++k)
                                cb->FxM[mslot][k] = d.FxMasks->M[order[mslot]][k];
                        }
                        std::memcpy(cb->FxPts, d.FxMasks->Pts, (size_t)std::min(d.FxMasks->PointCount, kMaskPoolPoints) * 2 * sizeof(float));
                    }
                }
                UploadFxExt(d, order, orderN);
                Ctx->CommitShaderResources(mpOk ? ic.Srb : AdjSrb.RawPtr(), RESOURCE_STATE_TRANSITION_MODE_TRANSITION);
                DrawAttribs da;
                da.NumVertices = 6;
                Ctx->Draw(da);
                {
                    const int adjOrd = (int)FxLayerCount++;
                    GpuSub(SparkyPerf::GpuFlatFx0 + (adjOrd < 3 ? adjOrd : 3));
                    FxCoverPixels += (uint64_t)CanvasW * (uint64_t)CanvasH;
                    DiagInlineLayer(d, adjDi, PlanSource::Adjust, ic, adjOrd, (float)CanvasW * (float)CanvasH);
                }
                if (mpOk)
                    InlineChainEnd(ic);
            }
            continue;
        }

        if (d.Slot < 0 || d.Slot >= (int)Slots.size())
            continue;
        Slot& s = Slots[d.Slot];

        // GPU text layer: drawn directly onto the canvas (with hardware MSAA) unless shader transitions, shader effects, or <100% opacity with overlapping passes need the pre-rendered TextRT
        if (d.IsText)
        {
            const bool depthQuad = (d.Depth || ViewActive) && PsoDepth;
            const bool needsRt   = (d.FxCount > 0) || (!depthQuad && d.TransEffect > 0) || (!depthQuad && (d.PairRole >= 0 || d.SceneRole >= 0)) || (d.Opacity < 0.999f && d.TextOverlap); // effects also run on a text of the 3D scene (transitions are flat only)
            if (!needsRt)
            {
                if (d.TextVertexCount == 0 || !TextPso || !TextSrb || !TextCb || !TextVb)
                    continue;
                const bool textDepth = (d.Depth || ViewActive) && TextPsoDepth;
                if (!textDepth)
                    flushSpan3D();
                SparkyPerf::Scoped perfFlat(SparkyPerf::FlatLayerRecord);
                ++cntFlat;
                if (depthDirty && !textDepth)
                {
                    applyWeather();
                    applyDof();
                    Ctx->ClearDepthStencil(dsv, CLEAR_DEPTH_FLAG, 1.f, 0, RESOURCE_STATE_TRANSITION_MODE_TRANSITION);
                    depthDirty = false;
                    PrepassRan = false;
                    MaskLive   = false;
                }
                if (!armMatte(d))
                    armBlend(d);
                IPipelineState* want = textDepth ? TextPsoDepth.RawPtr() : TextPso.RawPtr();
                if (bound != want)
                {
                    Ctx->SetPipelineState(want);
                    bound = want;
                }
                {
                    MapHelper<TextConsts> cb(Ctx, TextCb, MAP_WRITE, MAP_FLAG_DISCARD);
                    Mat4 mvp = Mul(d.Model, textDepth ? meshViewProj : viewProj);
                    if (textDepth)
                        mvp = layerDepthNudge(mvp);
                    std::memcpy(cb->Mvp, mvp.m, sizeof(cb->Mvp));
                    const bool planeOk = textDepth && textDepthPlane(mvp, cb->Plane);
                    if (!planeOk)
                        cb->Plane[0] = cb->Plane[1] = cb->Plane[2] = cb->Plane[3] = 0.f;
                    cb->Params[0] = d.Opacity;
                    cb->Params[1] = (textDepth && !planeOk) ? 7e-7f : 0.f; // fallback only: per pass depth step (must stay below layerDepthNudge's kStep / 5 passes)
                    cb->Params[2] = textDepth ? (float)std::min(depthLayerOrder, 256) : 0.f; // layer order for the slope scaled depth offset in the pixel shader
                    cb->Params[3] = textDepth ? 1.f : 0.f;
                }
                if (IShaderResourceVariable* sv = TextSrb->GetVariableByName(SHADER_TYPE_PIXEL, "g_Shadow"))
                    sv->Set(ShadowViewFor(d));
                Ctx->CommitShaderResources(TextSrb, RESOURCE_STATE_TRANSITION_MODE_TRANSITION);
                IBuffer* vbs[]  = {TextVb};
                Uint64   offs[] = {0};
                Ctx->SetVertexBuffers(0, 1, vbs, offs, RESOURCE_STATE_TRANSITION_MODE_TRANSITION, SET_VERTEX_BUFFERS_FLAG_RESET);
                DrawAttribs da;
                da.NumVertices         = d.TextVertexCount;
                da.StartVertexLocation = d.TextFirstVertex;
                Ctx->Draw(da);
                if (textDepth)
                    depthDirty = true;
                continue;
            }
        }

        {
            static thread_local char layerStage[96];
            std::snprintf(layerStage, sizeof(layerStage), "canvas: flat layer draw %zu, slot %d, %d effects", (size_t)(&d - Draws.data()), d.Slot, d.FxCount);
            g_stage = layerStage;
        }
        IShaderResourceBinding* srb = d.IsText ? s.TextSrb.RawPtr() : (d.Srb ? d.Srb : s.Srb.RawPtr());
        if (!srb || !s.Cb)
            continue;
        // A padded layer whose pad pass is still compiling is held back for these frames (see PassExecutor.cpp): drawn without that pass its picture would be stretched over the bigger quad.
        {
            const size_t holdIdx = (size_t)(&d - Draws.data());
            if (holdIdx < MpOfDraw.size() && MpOfDraw[holdIdx].Hold)
                continue;
        }

        // A flat (2D) layer covers whatever is behind it: the depth of the 3D scene is thrown away first. A picture of the 3D scene keeps it.
        const bool depthQuad = (d.Depth || ViewActive) && PsoDepth;
        if (!depthQuad)
            flushSpan3D(); // a flat layer covers the 3D scene drawn so far: see-through parts, particles and isolated 3D objects must be in by then
        SparkyPerf::Scoped perfFlat(SparkyPerf::FlatLayerRecord); // to the end of this iteration
        ++cntFlat;
        if (depthDirty && !depthQuad)
        {
            applyWeather();
            applyDof();
            Ctx->ClearDepthStencil(dsv, CLEAR_DEPTH_FLAG, 1.f, 0, RESOURCE_STATE_TRANSITION_MODE_TRANSITION);
            depthDirty = false;
            PrepassRan = false;
            MaskLive   = false; // the mask belonged to the depth that is gone
        }
        // A clip of a pair transition is drawn alone into its role target (see finishPair). Its own blend mode is ignored: the pair shader composites it.
        // Stage 11 sceneRole: a clip of a 3D scene transition is drawn alone into PairMS[role] / PairRT[role] and resolved immediately for 3D meshes to sample via SR_SetLastDrawLiveTex.
        bool pairRole  = false;
        bool sceneRole = false;
        if (d.SceneRole >= 0 && !depthQuad && !ViewActive && EnsurePair())
        {
            flushBlended();
            const int     role = d.SceneRole ? 1 : 0;
            ITextureView* prtv = (PairMS[role] ? PairMS[role] : PairRT[role])->GetDefaultView(TEXTURE_VIEW_RENDER_TARGET);
            rtv                = prtv;
            Ctx->SetRenderTargets(1, &rtv, dsv, RESOURCE_STATE_TRANSITION_MODE_TRANSITION);
            if ((SceneRoleMask & (1 << role)) == 0)
            {
                const float transparent[] = {0.f, 0.f, 0.f, 0.f};
                Ctx->ClearRenderTarget(rtv, transparent, RESOURCE_STATE_TRANSITION_MODE_TRANSITION);
            }
            Ctx->SetViewports(1, &vp, (Uint32)RtW, (Uint32)RtH);
            Ctx->SetScissorRects(1, &scissor, (Uint32)RtW, (Uint32)RtH);
            bound     = nullptr;
            sceneRole = true;
        }
        else if (d.PairRole >= 0 && !depthQuad && !ViewActive && pairSwitchOn && EnsurePair() && GetTransitionPairPso(d.PairEffect) != nullptr)
        {
            flushBlended(); // the see through parts of the 3D scene must be on the canvas before it is left
            const int     role = d.PairRole ? 1 : 0;
            ITextureView* prtv = (PairMS[role] ? PairMS[role] : PairRT[role])->GetDefaultView(TEXTURE_VIEW_RENDER_TARGET);
            if (!pair.On)
            {
                pair.On   = true;
                pair.Id   = d.PairId;
                pair.Mask = 0;
            }
            rtv = prtv;
            Ctx->SetRenderTargets(1, &rtv, dsv, RESOURCE_STATE_TRANSITION_MODE_TRANSITION);
            if ((pair.Mask & (1 << role)) == 0)
            {
                const float transparent[] = {0.f, 0.f, 0.f, 0.f};
                Ctx->ClearRenderTarget(rtv, transparent, RESOURCE_STATE_TRANSITION_MODE_TRANSITION); // the depth buffer is NOT cleared: it is the canvas'
            }
            Ctx->SetViewports(1, &vp, (Uint32)RtW, (Uint32)RtH);
            Ctx->SetScissorRects(1, &scissor, (Uint32)RtW, (Uint32)RtH);
            bound = nullptr;
            pair.Mask |= 1 << role;
            pair.Cmd = &d;
            pairRole = true;
        }
        else if (!armMatte(d))
            armBlend(d); // a layer with a blend mode is drawn into the isolate target from here on; finishBlend mixes it into the canvas
        IPipelineState* want = depthQuad ? ((d.SoftDepth && PsoDepthSoft) ? PsoDepthSoft.RawPtr() : PsoDepth.RawPtr()) : Pso.RawPtr();

        // A layer inside a shader transition (SR_SetLastDrawTransition) is drawn with the transition's pixel shader. Flat layers only: the depth tested
        // variant (the 3D scene, the scene viewer) draws it plain. When the transition cannot be used (unknown, or it failed to compile) the layer is
        // drawn plain and fades like a cross dissolve, so the cut is still a transition.
        // A layer with effects inside a transition: its effects ran into textures first. This draw is then its TRANSITION pass: the transition's pipeline for a pass (reads the last texture of the effects,
        // Fetch = what they made), drawn with the transition's inputs. When those passes could not run (named in the report) the layer is drawn through the plain transition without its effects: cheaper, never slower.
        const MpDraw* mpTrans = nullptr;
        if (d.TransEffect > 0 && !depthQuad && d.FxCount > 0)
        {
            const size_t ti = (size_t)(&d - Draws.data());
            if (ti < MpOfDraw.size() && MpOfDraw[ti].Active && MpOfDraw[ti].IsTransition && MpOfDraw[ti].FinalPso && MpOfDraw[ti].FinalSrb)
                mpTrans = &MpOfDraw[ti];
        }
        float transFade = 1.f;
        bool  transOn   = false;
        if (mpTrans)
        {
            want    = mpTrans->FinalPso;
            transOn = true;
        }
        else if (d.TransEffect > 0 && !depthQuad)
        {
            if (IPipelineState* tp = GetTransitionPso(d.TransEffect))
            {
                want    = tp;
                transOn = true;
            }
            else
                transFade = d.TransIncoming > 0.5f ? d.TransProgress : (d.TransPartner > 0.5f ? 1.f : 1.f - d.TransProgress);
        }

        // A pair transition clip that could not be drawn as a role (see above): a plain cross dissolve, logged. The arriving clip fades in over the leaving one, which stays solid while it exists.
        if (d.PairRole >= 0 && !pairRole && d.TransEffect <= 0)
        {
            transFade = d.PairRole == 1 ? d.PairProgress : (d.PairHasTo > 0.5f ? 1.f : 1.f - d.PairProgress);
            if (FxDiagNow)
                FxDiagBuild += "PAIR legacy=pair transitions are 2D only (or switched off), cross dissolve\n";
        }

        // A layer carrying shader effects (SR_SetLastDrawEffects) is drawn with the pipeline of its LAST pass (PassExecutor.cpp ran the passes in front of it into textures, this draw reads the last one), or with the
        // pipeline of its one and only pass. A picture of the 3D scene (depthQuad) gets the depth tested variant (no transition: those are flat only). An effect that does not compile is left out of its pass
        // (SR_GetEffectError says why); with none left, or while its pass is still compiling, the layer is drawn plain.
        FxMask fxKept;
        const MpDraw* mpFinal = nullptr; // the layer's earlier passes are in a pool texture, this draw is its LAST pass (or the transition pass)
        if (d.FxCount > 0)
        {
            const size_t drawIdx = (size_t)(&d - Draws.data());
            if (mpTrans)
            {
                mpFinal = mpTrans; // the pipeline is already chosen above (the transition pass); it runs no effect of its own, so fxKept stays empty
                srb     = mpFinal->FinalSrb;
            }
            else if (!transOn && drawIdx < MpOfDraw.size() && MpOfDraw[drawIdx].Active && MpOfDraw[drawIdx].FinalSrb)
            {
                mpFinal = &MpOfDraw[drawIdx];
                srb     = mpFinal->FinalSrb;
                if (mpFinal->FinalPso && mpFinal->FinalKept.any())
                {
                    want   = mpFinal->FinalPso;
                    fxKept = mpFinal->FinalKept;
                }
            }
            else if (!transOn && drawIdx < MpOfDraw.size() && MpOfDraw[drawIdx].OnePass)
            {
                // the plan has ONE pass: that pass is drawn straight onto the canvas from the layer's own picture
                if (IPipelineState* fp = GetOnePassPso(d.FxIds, d.FxCount, &fxKept, depthQuad))
                    want = fp;
                else
                    fxKept.reset();
            }
        }
        // The chain indices of the effects this draw runs, in the order of its pipeline (slot k of the constants = fxOrder[k]): the last pass of the plan, or the one pass of a one pass plan
        int fxOrder[kMaxFx];
        int fxN = 0;
        if (mpFinal)
        {
            for (size_t k = 0; k < mpFinal->FinalFx.size() && fxN < kMaxFx; ++k)
            {
                if (mpFinal->FinalKept.test(k))
                    fxOrder[fxN++] = mpFinal->FinalFx[k];
            }
        }
        else
        {
            for (int e = 0; e < d.FxCount && e < kMaxFx; ++e)
            {
                if (fxKept.test((size_t)e))
                    fxOrder[fxN++] = e;
            }
        }
        // GPU timing + the effect report: a layer that really runs effects is timed on its own (a timestamp before it closes the plain draws, one after it files the layer under GpuFlatFx0..3)
        const bool mpPresent = mpFinal && mpFinal->Present; // Stage 6: the chain ends with a Gaussian Blur: this draw only presents the blur's result (plain layer pipeline, no effect shader)
        const size_t plainIdx = (size_t)(&d - Draws.data());
        const bool   mpPlain  = plainIdx < MpOfDraw.size() && !MpOfDraw[plainIdx].WhyPlain.empty(); // its effects did not run: reported with the reason (no silent fallback)
        const bool fxDraw    = d.FxCount > 0 && (fxKept.any() || mpPresent || mpTrans || mpPlain); // the transition pass of a layer with effects is timed and reported like any pass
        int        fxOrd     = -1;
        float      fxCoverPx = 0.f;
        if (fxDraw)
        {
            fxOrd = (int)FxLayerCount; // draw order among the effect layers of this frame
            GpuSub(SparkyPerf::GpuColorDraws);
        }
        // ---- Stage 07: the BACKDROP. A layer whose last pass (this draw) has an effect with `sparky:backdrop` reads the canvas under it: copied here, right before the layer is drawn (Frame/Backdrop.cpp).
        // Only this draw can have it (the passes in front of it ran before the canvas had anything under the layer). A transition, a pair role, a blend mode, a picture of the 3D scene and the scene view have none.
        ITexture*    bdTex   = nullptr;
        BackdropRect bdRect;
        const char*  bdState = "none";
        const char*  bdWhy   = "";
        const size_t bdIdx   = (size_t)(&d - Draws.data());
        const bool   bdWants = d.FxCount > 0 && DrawWantsBackdrop(d);
        if (bdWants)
        {
            bool lastHas = false; // an effect of THIS draw's pipeline carries the marker
            for (int k = 0; k < fxN; ++k)
            {
                auto it = ShaderEffects.find(d.FxIds[fxOrder[k]]);
                lastHas = lastHas || (it != ShaderEffects.end() && it->second.UsesBackdrop);
            }
            if (!SparkyBackdropEnabled())
                bdWhy = "SPARKYEDIT_FX_BACKDROP=off";
            else if (transOn || mpTrans)
                bdWhy = "inside a transition";
            else if (depthQuad || ViewActive)
                bdWhy = "a picture of the 3D scene / the scene view";
            else if (pairRole || sceneRole)
                bdWhy = "a clip of a pair or scene transition";
            else if (blendOn)
                bdWhy = "the layer has a blend mode";
            else if (!fxKept.any())
                bdWhy = "the effects of this pass did not run (compiling or failed)";
            else if (!lastHas)
                bdWhy = "the backdrop effect is not in the layer's last pass (put it last in the effect list)";
            else if (BackdropGroupEnd > 0 && bdIdx > BackdropGroupFirst && bdIdx < BackdropGroupEnd && BackdropTex)
            {
                bdTex   = BackdropTex.RawPtr(); // a copy taken for an earlier layer of the group holds this layer's rectangle too
                bdRect  = BackdropCapRect;
                bdState = "shared";
                ++BackdropShared;
            }
            else
            {
                BackdropRect own, uni;
                size_t       last = bdIdx;
                if (!BackdropRectOf(d, viewProj, own))
                    bdWhy = "the layer is not on the canvas";
                else
                {
                    uni = own;
                    PlanBackdropGroup(bdIdx, viewProj, uni, last);
                    if (!EnsureBackdropTex(uni.W(), uni.H()))
                        bdWhy = "the backdrop texture could not be made";
                    else if (!CaptureBackdrop(uni)) // leaves the render targets unbound
                        bdWhy = "the canvas copy failed";
                    else
                    {
                        BackdropCapRect    = uni;
                        BackdropGroupFirst = bdIdx;
                        BackdropGroupEnd   = last + 1;
                        bdTex              = BackdropTex.RawPtr();
                        bdRect             = uni;
                        bdState            = "copy";
                        ++BackdropCopies;
                        BackdropPixels += (uint64_t)uni.W() * (uint64_t)uni.H();
                    }
                    Ctx->SetRenderTargets(1, &rtv, dsv, RESOURCE_STATE_TRANSITION_MODE_TRANSITION); // the canvas again (CaptureBackdrop unbound it, also when it failed half way)
                    Ctx->SetViewports(1, &vp, (Uint32)RtW, (Uint32)RtH);
                    Ctx->SetScissorRects(1, &scissor, (Uint32)RtW, (Uint32)RtH);
                    bound = nullptr;
                }
            }
        }

        // Stage 10: a DEPTH MESH. A picture of the 3D scene with a grid queued (SR_SetLastDrawDepthGrid) is drawn on the displaced grid with the layer pixel shader: the plain depth pipeline is swapped for the grid one.
        // A layer whose last pass is an effect pipeline, in a transition or a pair, keeps the flat quad (with effects, the plan ends in a present pass, see PlanInput::DepthGrid).
        bool gridDraw = false;
        if (depthQuad && !transOn && !mpTrans && !pairRole && want == PsoDepth.RawPtr() && GridWanted(d))
        {
            want     = PsoDepthGrid.RawPtr();
            gridDraw = true;
        }

        if (bound != want)
        {
            Ctx->SetPipelineState(want);
            bound = want;
        }

        {
            MapHelper<Consts> cb(Ctx, s.Cb, MAP_WRITE, MAP_FLAG_DISCARD);
            // A picture of the 3D scene goes through the same camera as the meshes (depth term included): clip.z = a * z + b * w, so it intersects them properly
            Mat4 mvp = Mul(d.Model, depthQuad ? meshViewProj : viewProj);
            if (depthQuad)
                mvp = layerDepthNudge(mvp);
            std::memcpy(cb->Mvp, mvp.m, sizeof(cb->Mvp));
            if (fxDraw) // pixels of the canvas the layer's quad covers (the unit quad is 1 x 1, the clip space is 2 x 2): |det of the xy part| / 4 x canvas pixels
                fxCoverPx = std::fabs(mvp.m[0] * mvp.m[5] - mvp.m[1] * mvp.m[4]) * 0.25f * (float)CanvasW * (float)CanvasH;
            cb->Mode[0] = mpFinal ? mpFinal->Layout : (d.IsText ? -1.f : (d.Srb ? (float)SR_BGRA : (float)s.Layout)); // -1 = premultiplied TextRT / a pass texture; zero-copy textures are always RGB
            cb->Mode[1] = mpFinal ? mpFinal->Hd : ((!d.IsText && !d.Srb && s.Hd) ? 1.f : 0.f);
            cb->Mode[2] = d.Opacity * transFade;
            cb->Mode[3] = d.Alpha;

            // Transition inputs (all zero for an ordinary layer)
            cb->Trans[0]  = transOn ? d.TransProgress : 0.f;
            cb->Trans[1]  = transOn ? d.TransIncoming : 0.f;
            cb->Trans[2]  = transOn ? d.TransPartner : 0.f;
            cb->Trans[3]  = transOn ? d.TransSeed : 0.f;
            cb->TIn[0]    = transOn ? d.TransAspect : 1.f;
            cb->TIn[1]    = transOn ? (float)CanvasW : 1.f; // the canvas in pixels: the transition shader finds where on the canvas a pixel is
            cb->TIn[2]    = transOn ? (float)CanvasH : 1.f;
            cb->TIn[3]    = transOn ? d.TransCover : 1.f;
            for (int k = 0; k < 4; ++k)
                cb->TParams[k] = transOn ? d.TransParams[k] : 0.f;
            if (gridDraw)
            {
                // Stage 10 (kVSDepthGrid): the grid size (TIn is a transition's input; a depth mesh has none)
                const SRDepthGrid& grid = FrameGrids[(size_t)d.GridIndex];
                cb->TIn[0]              = (float)grid.Cols;
                cb->TIn[1]              = (float)grid.Rows;
            }

            // Shader effects: the parameters of the effects that are in the pipeline, packed in chain order
            std::memset(cb->FxP, 0, sizeof(cb->FxP));
            for (int slot = 0; slot < fxN; ++slot)
            {
                for (int k = 0; k < kFxFloats; ++k)
                    cb->FxP[slot][k] = d.FxParams[fxOrder[slot]][k];
            }
            if (transOn && d.TransExt)
            {
                for (int k = 0; k < kFxFloats; ++k)
                    cb->FxP[0][k] = d.TransExt->V[k];
            }
            cb->FxIn[0] = fxKept.any() ? d.FxTime : 0.f;
            cb->FxIn[1] = fxKept.any() ? d.FxAspect : 1.f;
            cb->FxIn[2] = cb->FxIn[3] = 0.f;
            if (!transOn && fxKept.any())
                FillAuxConsts(*cb.operator->(), d); // Stage 05: g_TParams.xy for an effect's last pass (a transition keeps its own TParams, written above)
            if (mpTrans)
            {
                // Stage 7: the transition pass. FxIn.zw = the room of the quad AND of the texture it reads (kPSTransitionMpFetch); Trans / TIn / TParams keep the transition's inputs written above
                cb->FxIn[2] = mpTrans->PadX;
                cb->FxIn[3] = mpTrans->PadY;
            }
            else if (mpFinal && fxKept.any())
            {
                // Stage 4: padded picture space (kPSEffectMpFetch). FxIn.zw = the room of this draw's output (the quad is the padded one), Trans.xy = the room of what it reads (0 = the layer's own picture, else a pass texture)
                cb->FxIn[2]  = mpFinal->PadX;
                cb->FxIn[3]  = mpFinal->PadY;
                cb->Trans[0] = mpFinal->InPadX;
                cb->Trans[1] = mpFinal->InPadY;
            }
            std::memset(cb->FxM, 0, sizeof(cb->FxM));
            if (d.FxMasks && fxKept.any())
            {
                for (int mslot = 0; mslot < fxN; ++mslot)
                {
                    for (int k = 0; k < kMaskFloats; ++k)
                        cb->FxM[mslot][k] = d.FxMasks->M[fxOrder[mslot]][k];
                }
                std::memcpy(cb->FxPts, d.FxMasks->Pts, (size_t)std::min(d.FxMasks->PointCount, kMaskPoolPoints) * 2 * sizeof(float));
            }
            if (bdTex)
            {
                // Stage 07 (kPSBackdropDecl): TIn = the copied rectangle in canvas pixels, Trans.zw = the canvas size, TParams.z = 1 (an effect pass never uses these constants otherwise)
                cb->TIn[0]    = (float)bdRect.X0;
                cb->TIn[1]    = (float)bdRect.Y0;
                cb->TIn[2]    = (float)bdRect.W();
                cb->TIn[3]    = (float)bdRect.H();
                cb->Trans[2]  = (float)RtW;
                cb->Trans[3]  = (float)RtH;
                cb->TParams[2] = 1.f;
            }
        }

        if (fxDraw)
        {
            // the effect report: how this layer's chain runs. MULTI = as passes (two or more) or as its one pass, PLAIN = the effects did not run in this draw (the reason is on the M line)
            const size_t di        = (size_t)(&d - Draws.data());
            const char*  mode      = "PLAIN";
            const char*  why       = "";
            const bool   mpOnePass = di < MpOfDraw.size() && MpOfDraw[di].OnePass; // a plan with ONE pass
            if (mpFinal || mpOnePass)
                mode = "MULTI";
            ++FxLayerCount;
            FxCoverPixels += (uint64_t)fxCoverPx;
            if (FxDiagNow)
            {
                int sw = 0, sh = 0;
                if (mpFinal)
                {
                    sw = mpFinal->W;
                    sh = mpFinal->H;
                }
                else if (d.IsText)
                {
                    sw = s.TextRtW;
                    sh = s.TextRtH;
                }
                else
                {
                    sw = s.Width;
                    sh = s.Height;
                }
                char head[400];
                std::snprintf(head, sizeof(head), "L %d draw=%d slot=%d src=%dx%d cover=%llu mode=%s why=", fxOrd, (int)di, d.Slot, sw, sh, (unsigned long long)fxCoverPx, mode);
                FxDiagBuild += head;
                FxDiagBuild += why;
                FxDiagBuild += " fx=";
                for (int e = 0; e < d.FxCount && e < kMaxFx; ++e)
                {
                    auto        it     = ShaderEffects.find(d.FxIds[e]);
                    const bool  failed = it == ShaderEffects.end() || it->second.Failed;
                    char        b[48];
                    std::snprintf(b, sizeof(b), "%d%s:", d.FxIds[e], failed ? "!" : "");
                    FxDiagBuild += b;
                    for (int k = 0; k < kFxFloats; ++k)
                    {
                        std::snprintf(b, sizeof(b), "%g%s", (double)d.FxParams[e][k], k + 1 < kFxFloats ? "," : "");
                        FxDiagBuild += b;
                    }
                    if (e + 1 < d.FxCount && e + 1 < kMaxFx)
                        FxDiagBuild += ";";
                }
                FxDiagBuild += "\n";

                // The plan of this chain (Frame/ChainPlanner.h): the passes it is split into.
                {
                    PlanInput pin;
                    pin.FxIds        = d.FxIds;
                    pin.Count        = std::min(d.FxCount, (int)kMaxFx);
                    pin.Source       = d.IsText ? PlanSource::Text : PlanSource::Flat;
                    pin.InTransition = d.TransEffect > 0 && !depthQuad; // a picture of the 3D scene is drawn plain (no transition)
                    pin.DepthOrView  = d.Depth || ViewActive;
                    pin.DepthGrid    = GridWanted(d); // Stage 10
                    const PassPlan plan = PlanChain(pin, [this](int id) { return FxClassOf(id); });
                    char pl[160];
                    std::snprintf(pl, sizeof(pl), "P draw=%d passes=%d tex=%d skipped=%d pad=%d plan=", (int)di, (int)plan.Passes.size(), plan.TexturePasses(), plan.Skipped, plan.PadFx);
                    FxDiagBuild += pl;
                    FxDiagBuild += FormatPlanNamed(plan, d.FxIds); // Stage 06: multi pass effects spelled out as <id>#<pass>
                    FxDiagBuild += "\n";

                    // What the pass renderer did with this layer.
                    //   "M draw=<i> state=<multi|one|plain> passes=<n> ran=<k> skipped=<j> size=<w>x<h> src=<w>x<h> degraded=<0|1> quality=<final|preview> ... why=<reason>"
                    //   multi = drawn as passes (ran = passes written into textures, the last pass is the canvas draw); one = the plan has one pass; plain = the effects did not run this frame (the reason follows)
                    {
                        const MpDraw  none{};
                        const MpDraw& mp    = di < MpOfDraw.size() ? MpOfDraw[di] : none;
                        const char*   state = mp.Active ? "multi" : (mp.OnePass ? "one" : "plain");
                        char          ml[480];
                        // Stage 4: padx / pady = the layer's room per side (picture widths / heights, 0 = no pad effect with room), full = the padded picture's own size (picture + room)
                        std::snprintf(ml, sizeof(ml), "M draw=%d state=%s passes=%d ran=%d skipped=%d size=%dx%d src=%dx%d degraded=%d quality=%s padx=%.4f pady=%.4f full=%dx%d blur=%d blurIdle=%d compiling=%d multi=%d multiSub=%d why=", (int)di, state, mp.Passes, mp.PassesRan, mp.Skipped, mp.W, mp.H,
                                      mp.SrcW, mp.SrcH, mp.Degraded ? 1 : 0, FinalQuality ? "final" : "preview", mp.PadX, mp.PadY, mp.FullW, mp.FullH, mp.HostRan, mp.HostIdle, mp.Compiling ? 1 : 0, mp.MultiRan, mp.MultiSub);
                        FxDiagBuild += ml;
                        FxDiagBuild += mp.Active || mp.OnePass ? "" : (mp.WhyPlain.empty() ? "no usable effect" : mp.WhyPlain.c_str());
                        FxDiagBuild += "\n";
                        if (!d.TmpNote.empty())
                            FxDiagBuild += d.TmpNote; // Stage 08: "T draw=<i> temporal=<full|none> window=.. size=.. mb=.. copies=.. why=.."
                        // Stage 07: "B draw=<i> backdrop=<copy|shared|none> rect=<x>,<y> <w>x<h> reach=<%> why=<reason>" for a layer with a `sparky:backdrop` effect (copy = this layer took the canvas copy, shared = it reads the group's copy)
                        if (bdWants)
                        {
                            char bl[200];
                            std::snprintf(bl, sizeof(bl), "B draw=%d backdrop=%s rect=%d,%d %dx%d reach=%.0f why=%s\n", (int)di, bdState, bdRect.X0, bdRect.Y0, bdRect.W(), bdRect.H(), (double)BackdropReachOf(d) * 100.0, bdWhy);
                            FxDiagBuild += bl;
                        }
                        // Stage 9: "K draw=<i> cache=<hit|miss|none|-> saved=<texture passes not run> why=<reason it is not kept>"
                        if (mp.CacheState != 0)
                        {
                            char kl[96];
                            std::snprintf(kl, sizeof(kl), "K draw=%d cache=%s saved=%d why=", (int)di, mp.CacheState == 2 ? "hit" : (mp.CacheState == 1 ? "miss" : "none"), mp.CacheSaved);
                            FxDiagBuild += kl;
                            FxDiagBuild += mp.CacheState == 3 ? mp.CacheWhy : std::string();
                            FxDiagBuild += "\n";
                        }
                    }
                }
            }
        }

        if (!transOn && fxKept.any())
            BindDrawAux(srb, d); // Stage 05: the depth / matte picture of this draw
        if (bdTex)
            BindBackdrop(srb, bdTex); // Stage 07: the canvas copy under the layer
        if (transOn && d.TransExt)
            UploadTransExt(*d.TransExt);
        else
            UploadFxExt(d, fxOrder, fxN);
        Ctx->CommitShaderResources(srb, RESOURCE_STATE_TRANSITION_MODE_TRANSITION);
        bool gridDone = false;
        if (gridDraw)
        {
            gridDone = DrawDepthGrid(d);
            if (FxDiagNow)
            {
                const SRDepthGrid& grid = FrameGrids[(size_t)d.GridIndex];
                char               gl[240];
                std::snprintf(gl, sizeof(gl), "G draw=%d grid=%dx%d cut=%d tris=%llu state=%s\n", (int)(&d - Draws.data()), grid.Cols, grid.Rows, grid.Idx.empty() ? 0 : 1,
                              (unsigned long long)(grid.Idx.empty() ? (size_t)grid.Cols * (size_t)grid.Rows * 2 : grid.Idx.size() / 3), gridDone ? "mesh" : "flat legacy=the grid could not be uploaded");
                FxDiagBuild += gl;
            }
            if (!gridDone)
            {
                // the grid could not be drawn: the flat quad as without the switch (same bindings; the quad's vertex shader reads only g_Mvp)
                Ctx->SetPipelineState(PsoDepth);
                bound = PsoDepth.RawPtr();
                Ctx->CommitShaderResources(srb, RESOURCE_STATE_TRANSITION_MODE_TRANSITION);
            }
        }
        if (!gridDone)
        {
            DrawAttribs da;
            da.NumVertices = 6;
            Ctx->Draw(da);
        }
        if (!transOn && fxKept.any())
            ClearDrawAux(srb, d);
        if (bdTex)
            BindBackdrop(srb, nullptr); // back to the placeholder: the next capture rewrites the texture
        if (fxOrd >= 0)
            GpuSub(SparkyPerf::GpuFlatFx0 + (fxOrd < 3 ? fxOrd : 3)); // the GPU time of this layer's state changes + draw call
        if (sceneRole)
        {
            const int role = d.SceneRole ? 1 : 0;
            if (PairMS[role])
            {
                Ctx->SetRenderTargets(0, nullptr, nullptr, RESOURCE_STATE_TRANSITION_MODE_TRANSITION);
                ResolveTextureSubresourceAttribs ra;
                ra.SrcTextureTransitionMode = RESOURCE_STATE_TRANSITION_MODE_TRANSITION;
                ra.DstTextureTransitionMode = RESOURCE_STATE_TRANSITION_MODE_TRANSITION;
                Ctx->ResolveTextureSubresource(PairMS[role], PairRT[role], ra);
            }
            SceneRoleMask |= (1 << role);
            rtv = mainRtv;
            Ctx->SetRenderTargets(1, &rtv, dsv, RESOURCE_STATE_TRANSITION_MODE_TRANSITION);
            Ctx->SetViewports(1, &vp, (Uint32)RtW, (Uint32)RtH);
            Ctx->SetScissorRects(1, &scissor, (Uint32)RtW, (Uint32)RtH);
            bound = nullptr;
        }
        if (depthQuad)
            depthDirty = true;
    }

    if (SceneBlockActive)
    {
        flushSpan3D();
        camera           = savedMainCamera;
        SceneBlockActive = false;
        UpdateLights();
    }

    finishMatte();
    finishPair();  // the last layer(s) of the frame were a pair transition
    finishBlend(); // the last layer of the frame had a blend mode
    if (isoPlainMaskSaved >= 0)
    {
        MaskLive          = isoPlainMaskSaved != 0;
        isoPlainMaskSaved = -1;
    }
    GpuSub(SparkyPerf::GpuColorDraws);
    flushSpan3D();
    applyWeather(true);
    applyDof(); // a scene with no flat layer over it: the depth buffer is still the 3D scene's
    GpuSub(SparkyPerf::GpuColorBlended);
    MaskLive = false;
    passDone("main colour pass (mesh draws)");

    // Scene view: the host's own geometry, over / inside the scene
    if (ViewActive)
    {
        {
            SparkyPerf::Scoped perfGeo(SparkyPerf::ViewGeoRecord);
            DrawGeo(0);
            DrawGeo(1);
        }
        GpuSub(SparkyPerf::GpuViewGeo);
    }

    if (CanvasMS)
    {
        SparkyPerf::Scoped perfResolve(SparkyPerf::MsaaResolveRecord);
        ResolveTextureSubresourceAttribs ra;
        ra.SrcTextureTransitionMode = RESOURCE_STATE_TRANSITION_MODE_TRANSITION;
        ra.DstTextureTransitionMode = RESOURCE_STATE_TRANSITION_MODE_TRANSITION;
        Ctx->ResolveTextureSubresource(CanvasMS, CanvasRT, ra);
    }

    // what this frame submitted (the host prints sum / calls = the average per frame)
    PerfAcc.Add(SparkyPerf::InfoDraws,        (uint64_t)Draws.size());
    PerfAcc.Add(SparkyPerf::InfoPrepassRuns,  cntPreRuns);
    PerfAcc.Add(SparkyPerf::InfoPrepassDraws, cntPreDraws);
    PerfAcc.Add(SparkyPerf::InfoPrepassTris,  cntPreTris);
    PerfAcc.Add(SparkyPerf::InfoPrepassPosDraws, cntPrePos);
    PerfAcc.Add(SparkyPerf::InfoColorDraws,   cntColDraws);
    PerfAcc.Add(SparkyPerf::InfoColorTris,    cntColTris);
    PerfAcc.Add(SparkyPerf::InfoBlendedDraws, cntBlended);
    PerfAcc.Add(SparkyPerf::InfoFlatLayers,   cntFlat);
    PerfAcc.Add(SparkyPerf::InfoCulledDraws,  cntCulled);
    PerfAcc.Add(SparkyPerf::InfoFxLayers,      FxLayerCount);
    PerfAcc.Add(SparkyPerf::InfoFxCoverPixels, FxCoverPixels);
    PerfAcc.Add(SparkyPerf::InfoMpLayers,          MpLayerCount);
    PerfAcc.Add(SparkyPerf::InfoMpTexPasses,       MpTexPasses);
    PerfAcc.Add(SparkyPerf::InfoMpPixels,          MpPixels);
    PerfAcc.Add(SparkyPerf::InfoMpPoolKB,          MpPoolKB);
    PerfAcc.Add(SparkyPerf::InfoMpScaled,          MpScaled);
    PerfAcc.Add(SparkyPerf::InfoMpDegraded,        MpDegradedCount);
    PerfAcc.Add(SparkyPerf::InfoMpOverBudget,      MpOverBudget);
    PerfAcc.Add(SparkyPerf::InfoMpBudgetKB,        MpBudgetKB);
    PerfAcc.Add(SparkyPerf::InfoMpPadded,          MpPadded);
    PerfAcc.Add(SparkyPerf::InfoMpCacheHits,       MpCacheHits);
    PerfAcc.Add(SparkyPerf::InfoMpCacheMisses,     MpCacheMisses);
    PerfAcc.Add(SparkyPerf::InfoMpCacheSaved,      MpCacheSaved);
    PerfAcc.Add(SparkyPerf::InfoMpCacheKB,         MpCacheKB);
    PerfAcc.Add(SparkyPerf::InfoGovLevel,          (uint64_t)GovLevel);
    if (FxDiagNow)
        FxDiag = FxDiagBuild; // empty when the frame had no effect layer
    PerfAcc.Add(SparkyPerf::InfoCanvasPixels, (uint64_t)RtW * (uint64_t)RtH);
    PerfAcc.Add(SparkyPerf::InfoMsaa,         (uint64_t)SampleCount);

    GpuMark(2);
    CanvasValid = true;
}
