// Api/Layers.cpp: queueing flat layers: pictures, zero copy decoder textures (SR_AddLayer*). Split out of the former SceneRenderer.cpp; the code is unchanged.
#include "Internal/RendererContext.h"
#include "Frame/ChainPlanner.h"
#include "Shaders/SparkyStdUse.h"
#include "Shaders/DepthMeshUse.h" // SparkyDepthMeshEnabled, kDepthGridMaxCells (Stage 10)

namespace
{
    // Stage 9: one 64 bit identity from two numbers (never 0: 0 means "unknown picture" to the static result cache)
    uint64_t MixSrcId(uint64_t a, uint64_t b)
    {
        uint64_t h = a * 0x9E3779B97F4A7C15ull;
        h ^= b + 0x7F4A7C15ull + (h << 6) + (h >> 2);
        h *= 0xFF51AFD7ED558CCDull;
        h ^= h >> 33;
        return h | 1ull;
    }
} // namespace

SR_API int SR_AddLayer(SRRenderer* r, int slotIndex, const void* pixels, int w, int h, int layout, const float* model, float opacity)
{
    if (!r || !pixels || !model || w <= 0 || h <= 0 || slotIndex < 0 || slotIndex > 64)
        return 0;
    if (layout < SR_BGRA || layout > SR_I420)
        return 0;

    CtxLock ctxLock; // UpdateTexture below runs on the shared immediate context
    if ((int)r->Slots.size() <= slotIndex)
        r->Slots.resize(slotIndex + 1);
    Slot& s = r->Slots[slotIndex];
    if (!r->EnsureSlot(s, w, h, layout))
        return 0;

    const int cw = (w + 1) / 2, ch = (h + 1) / 2;
    const uint8_t* p = static_cast<const uint8_t*>(pixels);

    auto update = [&](ITexture* tex, const uint8_t* data, int tw, int th, int bytesPerPixel) {
        Box box{0, (Uint32)tw, 0, (Uint32)th};
        TextureSubResData sub;
        sub.pData  = data;
        sub.Stride = (Uint64)tw * bytesPerPixel;
        r->Ctx->UpdateTexture(tex, 0, 0, box, sub, RESOURCE_STATE_TRANSITION_MODE_TRANSITION, RESOURCE_STATE_TRANSITION_MODE_TRANSITION);
    };

    switch (layout)
    {
        case SR_BGRA:
            update(s.TexA, p, w, h, 4);
            break;
        case SR_NV12:
            update(s.TexA, p, w, h, 1);
            update(s.TexB, p + (size_t)w * h, cw, ch, 2);
            break;
        case SR_I420:
            update(s.TexA, p, w, h, 1);
            update(s.TexB, p + (size_t)w * h, cw, ch, 1);
            update(s.TexC, p + (size_t)w * h + (size_t)cw * ch, cw, ch, 1);
            break;
    }

    s.Hd = h >= 720 || w >= 1280; // SD material is BT.601, HD and up BT.709
    s.SrcVer = ++r->SrcCounter;   // Stage 9: pixels were uploaded: a new picture (SR_AddLayerReuse keeps this number)

    DrawCmd cmd;
    cmd.Slot = slotIndex;
    cmd.SrcId = s.SrcVer;
    std::memcpy(cmd.Model.m, model, sizeof(float) * 16);
    cmd.Opacity = std::clamp(opacity, 0.f, 1.f);
    r->Draws.push_back(cmd);
    return 1;
}

// Queues a draw of a slot that already holds this picture (same size and layout): no upload. Returns 0 when the slot cannot be reused.
SR_API int SR_AddLayerReuse(SRRenderer* r, int slotIndex, int w, int h, int layout, const float* model, float opacity)
{
    if (!r || !model || slotIndex < 0 || slotIndex >= (int)r->Slots.size())
        return 0;
    Slot& s = r->Slots[slotIndex];
    if (!s.TexA || !s.Srb || !s.Cb || s.Width != w || s.Height != h || s.Layout != layout)
        return 0;

    DrawCmd cmd;
    cmd.Slot = slotIndex;
    cmd.SrcId = s.SrcVer; // Stage 9: nothing was uploaded: the slot still holds the picture of its last SR_AddLayer (0 = never uploaded through it: unknown)
    std::memcpy(cmd.Model.m, model, sizeof(float) * 16);
    cmd.Opacity = std::clamp(opacity, 0.f, 1.f);
    r->Draws.push_back(cmd);
    return 1;
}

// Zero-copy layer: queues a draw of a decoder texture (ID3D11Texture2D*, BGRA / RGB, from the VideoDecoder.dll) without copying a pixel.
// Needs a renderer made with SR_CreateShared (the texture must belong to the same device). The pointer is borrowed: the first time a pointer
// is seen on a slot it is wrapped (and kept alive), after that it is a lookup. The decoder rotates a few textures per clip, so this settles
// after a handful of frames. Returns 0 on failure (SR_LastError says why when it is a setup problem).
// Finds or builds the wrapper (texture + SRB) of an external texture on a slot and queues its draw. Every zero-copy entry point ends here.
// `make` builds the Diligent texture the first time a key is seen on the slot. fence / cross: see DrawCmd (D3D12 decoder pictures only).
template <class MakeTexture>
static int AddExternalLayer(SRRenderer* r, int slotIndex, uint64_t key, const float* model, float opacity, uint64_t fence, bool cross, MakeTexture&& make)
{
    if ((int)r->Slots.size() <= slotIndex)
        r->Slots.resize(slotIndex + 1);
    Slot& s = r->Slots[slotIndex];
    if (!r->EnsureCb(s))
        return 0;

    ExtTex* hit = nullptr;
    for (ExtTex& e : s.Ext)
        if (e.Key == key) { hit = &e; break; }

    if (!hit)
    {
        // Keep the cache small. Never drop an entry that a draw queued this frame still points at.
        constexpr size_t kMaxPerSlot = 12;
        if (s.Ext.size() >= kMaxPerSlot)
        {
            size_t victim = s.Ext.size();
            for (size_t i = 0; i < s.Ext.size(); ++i)
                if (s.Ext[i].LastFrame != r->FrameId && (victim == s.Ext.size() || s.Ext[i].LastFrame < s.Ext[victim].LastFrame))
                    victim = i;
            if (victim == s.Ext.size())
            {
                g_lastError = "Too many zero-copy textures in one slot in one frame";
                return 0;
            }
            s.Ext.erase(s.Ext.begin() + victim);
        }

        ExtTex e;
        e.Key = key;
        e.Gen = ++r->SrcCounter; // Stage 9
        e.Tex = make();
        if (!e.Tex)
        {
            if (g_lastError.empty())
                g_lastError = "Diligent could not wrap the external texture";
            return 0;
        }
        ITextureView* view = e.Tex->GetDefaultView(TEXTURE_VIEW_SHADER_RESOURCE);
        if (!view)
        {
            g_lastError = "The external texture has no shader resource view (it needs a shader resource bind flag)";
            return 0;
        }

        r->CreateLayerSrb(r->Pso.RawPtr(), e.Srb);
        if (!e.Srb)
            return 0;
        ITextureView* dummy = r->Dummy->GetDefaultView(TEXTURE_VIEW_SHADER_RESOURCE);
        auto bind = [&](SHADER_TYPE stage, const char* name, IDeviceObject* obj) {
            if (IShaderResourceVariable* v = e.Srb->GetVariableByName(stage, name))
                v->Set(obj);
        };
        bind(SHADER_TYPE_PIXEL, "g_TexA", view);
        bind(SHADER_TYPE_PIXEL, "g_TexB", dummy);
        bind(SHADER_TYPE_PIXEL, "g_TexC", dummy);
        bind(SHADER_TYPE_VERTEX, "Constants", s.Cb);
        bind(SHADER_TYPE_PIXEL, "Constants", s.Cb);

        s.Ext.push_back(std::move(e));
        hit = &s.Ext.back();
    }
    hit->LastFrame = r->FrameId;

    DrawCmd cmd;
    cmd.Slot  = slotIndex;
    cmd.Srb   = hit->Srb.RawPtr();
    // Stage 9: the identity of the picture, for the static result cache.
    //   * a D3D12 decoder picture (fence != 0): the wrapper + the fence value its pixels became ready at (the decoder reuses its textures, but every new picture comes with a new, growing fence value).
    //   * a D3D12 still image (fence 0, no decoder hand back): its texture is never written after SR_TextureCreate and the wrapper holds it alive, so the wrapper alone identifies it.
    //   * anything else (a D3D11 zero copy texture is rewritten in place by the decoder): unknown (0), the cache keeps nothing made from it.
    if (fence != 0)
        cmd.SrcId = MixSrcId(hit->Gen, fence);
    else if (r->D12 && !cross)
        cmd.SrcId = MixSrcId(hit->Gen, 0x5711ull);
    cmd.Fence = fence;
    cmd.Cross = cross ? hit->Tex.RawPtr() : nullptr;
    std::memcpy(cmd.Model.m, model, sizeof(float) * 16);
    cmd.Opacity = std::clamp(opacity, 0.f, 1.f);
    r->Draws.push_back(cmd);
    return 1;
}

// Zero-copy layer: queues a draw of a decoder texture (ID3D11Texture2D*, BGRA / RGB, from the VideoDecoder.dll) without copying a pixel.
// Needs a renderer made with SR_CreateShared (the texture must belong to the same device). The pointer is borrowed: the first time a pointer
// is seen on a slot it is wrapped (and kept alive), after that it is a lookup. Returns 0 on failure (SR_LastError says why when it is a setup problem).
// On a D3D12 renderer (SR_CreateD3D12Shared) the pointer is a still image's ITexture* from SR_TextureCreate instead; decoder pictures use SR_AddLayerSharedEx.
SR_API int SR_AddLayerTexture(SRRenderer* r, int slotIndex, void* d3d11Texture2D, const float* model, float opacity)
{
    if (!r || !d3d11Texture2D || !model || slotIndex < 0 || slotIndex > 64)
        return 0;

    const uint64_t key = (uint64_t)(uintptr_t)d3d11Texture2D;
    if (r->D12 || r->Vk)
    {
        return AddExternalLayer(r, slotIndex, key, model, opacity, 0, false,
                                [&] { return RefCntAutoPtr<ITexture>(static_cast<ITexture*>(d3d11Texture2D)); }); // AddRef()s it
    }
#ifdef _WIN32
    if (!r->Shared || !r->Dev11)
    {
        g_lastError = "SR_AddLayerTexture needs a renderer created with SR_CreateShared or SR_CreateD3D12Shared";
        return 0;
    }
    return AddExternalLayer(r, slotIndex, key, model, opacity, 0, false, [&] {
        RefCntAutoPtr<ITexture> t;
        r->Dev11->CreateTexture2DFromD3DResource(static_cast<ID3D11Texture2D*>(d3d11Texture2D), RESOURCE_STATE_UNDEFINED, &t); // AddRef()s the D3D texture
        return t;
    });
#else
    g_lastError = "SR_AddLayerTexture needs a Vulkan/D3D12 renderer";
    return 0;
#endif
}

// D3D12 only: queues a draw of a decoder picture, zero copy. sharedHandle = GpuVideoFrame.RgbSharedHandle, sharedId = RgbId (the cache key: a handle
// NUMBER can be reused by Windows after the decoder closes it, the id never is), fenceValue = FenceValue (the queue waits for it before the pixels are
// read). flags as SR_AddLayerTextureEx: 1 = straight alpha, 2 = a picture of the 3D scene (depth tested), 4 = soft edged picture (depth tested, never written).
SR_API int SR_AddLayerSharedEx(SRRenderer* r, int slotIndex, void* sharedHandle, uint64_t sharedId, uint64_t fenceValue, const float* model, float opacity, int flags)
{
#ifdef _WIN32
    if (!r || !sharedHandle || sharedId == 0 || !model || slotIndex < 0 || slotIndex > 64)
        return 0;
    if (!r->D12 || !r->Dev12)
    {
        g_lastError = "SR_AddLayerSharedEx needs a renderer created with SR_CreateD3D12Shared";
        return 0;
    }

    const int ok = AddExternalLayer(r, slotIndex, sharedId | (1ull << 63), model, opacity, fenceValue, true, [&] {
        RefCntAutoPtr<ITexture>                 t;
        Microsoft::WRL::ComPtr<ID3D12Resource>  res;
        const HRESULT hr = r->Dev12->GetD3D12Device()->OpenSharedHandle((HANDLE)sharedHandle, IID_PPV_ARGS(res.GetAddressOf()));
        if (FAILED(hr) || !res)
        {
            g_lastError = "Could not open the decoder picture in D3D12 (HRESULT " + std::to_string((unsigned)hr) + ")";
            return t;
        }
        r->Dev12->CreateTextureFromD3DResource(res.Get(), RESOURCE_STATE_COMMON, &t); // a shared resource starts in COMMON; AddRef()s the resource
        return t;
    });
    if (ok && !r->Draws.empty())
    {
        if (flags & 1)
            r->Draws.back().Alpha = 1.f;
        if (flags & 2)
            r->Draws.back().Depth = true;
        if (flags & 4)
            r->Draws.back().SoftDepth = true;
    }
    return ok;
#else
    (void)r; (void)slotIndex; (void)sharedHandle; (void)sharedId; (void)fenceValue; (void)model; (void)opacity; (void)flags;
    g_lastError = "SR_AddLayerSharedEx is only supported on Windows D3D12";
    return 0;
#endif
}

// Same as SR_AddLayerTexture, but the picture's alpha channel (straight alpha, BGRA) shapes the layer: pixels with alpha 0 stay transparent.
SR_API int SR_AddLayerTextureAlpha(SRRenderer* r, int slotIndex, void* d3d11Texture2D, const float* model, float opacity)
{
    const int ok = SR_AddLayerTexture(r, slotIndex, d3d11Texture2D, model, opacity);
    if (ok && !r->Draws.empty())
        r->Draws.back().Alpha = 1.f;
    return ok;
}

// Same as SR_AddLayerTexture with flags: 1 = the picture's own straight alpha shapes the layer (like SR_AddLayerTextureAlpha),
// 2 = the picture lives in the 3D scene: it is depth tested against the meshes and the other 3D pictures, so they cut into each other like real geometry.
// 4 = (with 2) the picture has soft, see through edges (particles): it is depth tested but never writes depth, so its faint rim cannot hide what is drawn behind it.
SR_API int SR_AddLayerTextureEx(SRRenderer* r, int slotIndex, void* d3d11Texture2D, const float* model, float opacity, int flags)
{
    const int ok = SR_AddLayerTexture(r, slotIndex, d3d11Texture2D, model, opacity);
    if (ok && !r->Draws.empty())
    {
        if (flags & 1)
            r->Draws.back().Alpha = 1.f;
        if (flags & 2)
            r->Draws.back().Depth = true;
        if (flags & 4)
            r->Draws.back().SoftDepth = true;
    }
    return ok;
}

// Drops every wrapped decoder texture (and the draws that point at them). Call it when clips are released or the project closes,
// so VRAM held by wrappers of closed clips is freed, and always before destroying the decoder.
SR_API void SR_ReleaseExternalTextures(SRRenderer* r)
{
    if (!r)
        return;
    r->Draws.clear();
    for (Slot& s : r->Slots)
        s.Ext.clear();
}

// Registers (or replaces) the HLSL of a shader transition: `source` defines float4 Transition(TransitionInput t) (see kPSTransitionHead in
// Shaders/LayerShaders.h). `effect` is the host's index for it, >= 1. Nothing is compiled here: the pipeline is built the first time a layer is drawn with it.
SR_API int SR_RegisterTransitionShader(SRRenderer* r, int effect, const char* source)
{
    if (!r || effect < 1 || !source || !*source)
        return 0;

    TransitionEffect& fx = r->TransitionEffects[effect];
    if (fx.Source != source)
    {
        fx.Source = source;
        fx.Pso.Release();
        fx.Tried  = false;
        fx.Failed = false;
        fx.Error.clear();
        fx.PsoMp.Release(); // Stage 7: the transition as the last pass of a layer with effects
        fx.TriedMp = false;
        fx.ErrorMp.clear();
        fx.PsoPair.Release(); // Stage 03: the same source as a pair transition
        fx.TriedPair  = false;
        fx.PairLogged = false;
    }
    return 1;
}

// Marks the layer queued last (any SR_AddLayer*) as part of a shader transition: it is drawn with the transition's pixel shader.
// progress 0..1; incoming 1 = the arriving clip; partner 1 = the other clip of the cut is drawn too; seed 0..1 (the same for both clips of one transition);
// aspect = picture width / height; params = the transition's four parameters (null = zeros). No effect on meshes.
// partner: 0 = alone, 1 = the other clip is drawn too and the arriving one covers the leaving one completely, 2 = the other clip is drawn too but the arriving one
// does NOT cover the leaving one (smaller, moved or see-through picture): the leaving clip then has to go away by itself (TransitionInput.cover).
SR_API void SR_SetLastDrawTransition(SRRenderer* r, int effect, float progress, int incoming, int partner, float seed, float aspect, const float* params)
{
    if (!r || r->Draws.empty() || r->Draws.back().Mesh >= 0)
        return;

    DrawCmd& d      = r->Draws.back();
    d.TransEffect   = effect;
    d.TransProgress = std::clamp(progress, 0.f, 1.f);
    d.TransIncoming = incoming ? 1.f : 0.f;
    d.TransPartner  = partner ? 1.f : 0.f;
    d.TransCover    = partner == 2 ? 0.f : 1.f;
    d.TransSeed     = std::clamp(seed, 0.f, 1.f);
    d.TransAspect   = aspect > 0.f ? aspect : 1.f;
    for (int k = 0; k < 4; ++k)
        d.TransParams[k] = params ? params[k] : 0.f;
    d.TransExt.reset();
}

// Stage 03 pair transitions: marks the layer queued last as one clip of a PAIR transition (`"mode": "pair"`, see kPSPairDecl). It is NOT drawn onto the canvas: it is drawn alone into its own canvas sized
// texture (effects, transform and opacity applied), and when the other clip (same pairId) has been drawn too, one full canvas pass runs the transition's pair shader over both. Queue the two clips back to back
// (the leaving one first), nothing between them. role: 0 = the leaving clip, 1 = the arriving clip. hasFrom / hasTo: 0 when that side does not exist (a Head / Tail transition). params16 = up to 16 floats
// (the transition's 15 parameters, null = zeros). seed 0..1, time = seconds since the transition began, duration = its length in seconds, aspect = canvas width / height.
// Flat layers only (a depth tested layer, the scene view and meshes are drawn as a plain cross dissolve instead). SPARKYEDIT_FX_PAIR=off does the same for all of them.
SR_API void SR_SetLastDrawPairTransition(SRRenderer* r, int effect, int role, int pairId, float progress, float seed, float time, float duration, float aspect, int hasFrom, int hasTo, const float* params16)
{
    if (!r || r->Draws.empty() || r->Draws.back().Mesh >= 0)
        return;

    DrawCmd& d     = r->Draws.back();
    d.PairRole     = role ? 1 : 0;
    d.PairId       = pairId;
    d.PairEffect   = effect;
    d.PairProgress = std::clamp(progress, 0.f, 1.f);
    d.PairSeed     = std::clamp(seed, 0.f, 1.f);
    d.PairTime     = time > 0.f ? time : 0.f;
    d.PairDuration = duration > 0.f ? duration : 0.f;
    d.PairAspect   = aspect > 0.f ? aspect : 1.f;
    d.PairHasFrom  = hasFrom ? 1.f : 0.f;
    d.PairHasTo    = hasTo ? 1.f : 0.f;
    for (int k = 0; k < 16; ++k)
        d.PairParams[k] = params16 ? params16[k] : 0.f;
    d.TransExt.reset();
}

SR_API int SR_TransitionFloatLimit()
{
    return kFxTotalFloats;
}

SR_API void SR_SetLastDrawTransitionExtras(SRRenderer* r, int count, const float* values)
{
    if (!r || r->Draws.empty() || r->Draws.back().Mesh >= 0)
        return;

    DrawCmd& d = r->Draws.back();
    d.TransExt.reset();
    if (!values || count <= 0)
        return;

    count = std::min(count, kFxTotalFloats);
    auto data = std::make_shared<TransExtData>();
    std::fill(data->V, data->V + kFxTotalFloats, 0.f);
    std::copy(values, values + count, data->V);
    d.TransExt = std::move(data);
}

// Stage 11 scene transitions: marks the flat layer queued last to render into the GPU role target (PairRT[role], 0 = From, 1 = To) with its full transform, opacity, and effect chain,
// then resolve immediately without drawing onto the main canvas. Model parts inside the following SR_BeginSceneBlock bind it via SR_SetLastDrawLiveTex (zero CPU readback).
SR_API void SR_SetLastDrawSceneRole(SRRenderer* r, int role)
{
    if (!r || r->Draws.empty() || r->Draws.back().Mesh >= 0)
        return;
    r->Draws.back().SceneRole = (role == 0 || role == 1) ? role : -1;
}

// The compiler output of a transition that failed to build (empty when it is fine or not built yet). Copies at most `size` - 1 characters; returns the full length.
SR_API int SR_GetTransitionError(SRRenderer* r, int effect, char* buffer, int size)
{
    if (!r)
        return 0;
    auto it = r->TransitionEffects.find(effect);
    if (it == r->TransitionEffects.end() || !it->second.Failed)
    {
        if (buffer && size > 0)
            buffer[0] = 0;
        return 0;
    }

    const std::string& e = it->second.Error;
    if (buffer && size > 0)
    {
        const int n = std::min<int>((int)e.size(), size - 1);
        std::memcpy(buffer, e.data(), (size_t)n);
        buffer[n] = 0;
    }
    return (int)e.size();
}

// ---- Shader effects of the Effects panel ----

// Registers (or replaces) the HLSL of a shader effect: `source` defines float4 Effect(EffectInput e) (see kPSEffectDecl in Shaders/LayerShaders.h). `effect` is the host's index for it, >= 1.
// Nothing is compiled here: the pipeline of a chain is built the first time a layer is drawn with it.
SR_API int SR_RegisterEffectShader(SRRenderer* r, int effect, const char* source)
{
    if (!r || effect < 1 || !source || !*source)
        return 0;

    ShaderEffect& fx = r->ShaderEffects[effect];
    if (fx.Source != source)
    {
        fx.Source = source;
        fx.Failed = false;
        fx.Error.clear();
        fx.GpuGaussian = std::strstr(source, "sparky:gpu-gaussian") != nullptr; // marker comment: see Effects/Blur/gaussianblur.hlsl
        fx.UsesPad     = std::strstr(source, "sparky:pad") != nullptr;
        fx.CutsPixels  = std::strstr(source, "sparky:cuts") != nullptr;
        fx.UsesDepth   = std::strstr(source, "sparky:depth") != nullptr; // Stage 05: the host hands the layer its source's depth picture (SR_SetLastDrawAux)
        fx.UsesMatte   = std::strstr(source, "sparky:matte") != nullptr;
        fx.UsesBackdrop  = std::strstr(source, "sparky:backdrop") != nullptr; // Stage 07: the canvas under the layer (FetchBackdrop), see Frame/Backdrop.cpp
        fx.BackdropReach = SparkyBackdropReachOf(source);
        fx.MultiPass   = std::strstr(source, "sparky:multipass") != nullptr; // Stage 06: a multi pass effect, see SR_RegisterEffectPasses
        fx.Passes.clear();
        if (fx.MultiPass)
        {
            fx.Failed = true; // until a valid pass table arrives
            fx.Error  = "a multi pass effect (sparky:multipass) needs its pass table: SR_RegisterEffectPasses was not called (or the SceneRenderer.dll is older than Stage 06)";
        }
        {
            // Stage 1 of the multi pass plan: what kind of effect is this (comments stripped before looking for Fetch, every effect file has Fetch(uv) in its header comment)
            const EffectSourceInfo info = ClassifyEffectSource(source);
            fx.SamplesInput    = info.SamplesInput;
            fx.Animated        = info.Animated;
            fx.PointwiseMarker = info.PointwiseMarker;
            fx.FetchCalls      = info.FetchCalls;
            fx.ClassLine       = FormatEffectClass(effect, info);
        }
        // Stage 8: the warm up builds this effect's pipelines alone in the background (PumpPipelines): the one pass pipeline of the effect alone (a one effect layer) and, for an effect that samples its input,
        // the two pass variants. Popped last in, first out. A Gaussian Blur is a host node, not a shader.
        if (!fx.GpuGaussian && !fx.MultiPass) // (a multi pass effect has no Effect function to build alone)
        {
            if (fx.SamplesInput)
            {
                r->FxWarmQueue.push_back(effect * 4 + 0);
                r->FxWarmQueue.push_back(effect * 4 + 1);
            }
            r->FxWarmQueue.push_back(effect * 4 + 2);
        }
        r->EffectChains.clear(); // every chain that had this effect in it is built again
        r->PsoPendingKeys.clear();
        ++r->EffectEpoch;        // Stage 9: whatever the static result cache kept was made by the old source
    }
    return 1;
}

// Stage 06: the pass table of a multi pass effect. Checked here (the C# side checks the same and names the pass; this is the safety net for any other host).
SR_API int SR_RegisterEffectPasses(SRRenderer* r, int effect, const SRPassDesc* passes, int count)
{
    if (!r || effect < 1 || !passes)
        return 0;
    auto it = r->ShaderEffects.find(effect);
    if (it == r->ShaderEffects.end() || !it->second.MultiPass)
        return 0;
    ShaderEffect& fx = it->second;
    auto refuse = [&](const std::string& why) {
        fx.Failed = true;
        fx.Error  = why;
        fx.Passes.clear();
        return 0;
    };
    if (count < 1 || count > MultiWork::kMax)
        return refuse("a multi pass effect needs 1 to " + std::to_string(MultiWork::kMax) + " passes, it has " + std::to_string(count));
    std::vector<SubPass> list;
    for (int i = 0; i < count; ++i)
    {
        const SRPassDesc& p = passes[i];
        SubPass           sp;
        sp.Name  = p.Name ? p.Name : "";
        sp.Entry = p.Entry ? p.Entry : "";
        const std::string at = "pass " + std::to_string(i) + " '" + sp.Name + "': ";
        if (sp.Name.empty() || sp.Entry.empty())
            return refuse(at + "a pass needs a name and an entry");
        sp.Scale = std::isfinite(p.Scale) ? std::clamp(p.Scale, 0.0625f, 1.f) : 1.f;
        sp.Input = p.Input;
        if (sp.Input < -1 || sp.Input >= i)
            return refuse(at + "its input must be 'source' or an EARLIER pass");
        sp.ExtraCount = p.ExtraCount;
        if (sp.ExtraCount < 0 || sp.ExtraCount > 3)
            return refuse(at + "at most 3 extra passes");
        for (int k = 0; k < sp.ExtraCount; ++k)
        {
            sp.Extra[k] = p.Extra[k];
            if (sp.Extra[k] < 0 || sp.Extra[k] >= i)
                return refuse(at + "an extra must be an EARLIER pass");
        }
        sp.Format = (p.Format == 1 && i + 1 < count) ? 1 : 0; // the last pass is always RGBA16F
        list.push_back(std::move(sp));
    }
    fx.Passes = std::move(list);
    fx.Failed = false;
    fx.Error.clear();
    r->EffectChains.clear();
    r->PsoPendingKeys.clear();
    ++r->EffectEpoch;
    return 1;
}

// Queues an ADJUSTMENT layer: no picture. When the canvas pass reaches it, everything drawn so far (the 3D scene, then the 2D layers below it) is copied and drawn back through the
// shader effect chain that SR_SetLastDrawEffects gives it, mixed in by `opacity`. Queue it in 2D layer order (it only sees what was queued before it). Not drawn in the scene view.
// Without effects it does nothing. Returns 0 when the renderer is missing.
SR_API int SR_AddAdjustment(SRRenderer* r, float opacity)
{
    if (!r)
        return 0;
    DrawCmd cmd;
    cmd.Slot     = -1;
    cmd.IsAdjust = true;
    cmd.Model    = Identity();
    cmd.Opacity  = std::clamp(opacity, 0.f, 1.f);
    r->Draws.push_back(cmd);
    return 1;
}

// Isolated 3D object: see SceneRenderer.h. The two markers only bracket the object's draws; the canvas pass (Frame/RenderCanvas.cpp) does the work. SR_SetLastDrawEffects after SR_EndIsolate gives
// the end marker its effect chain (a marker has Mesh -1, so those calls accept it).
SR_API int SR_BeginIsolate(SRRenderer* r)
{
    if (!r)
        return 0;
    DrawCmd cmd;
    cmd.Slot       = -1;
    cmd.IsIsoBegin = true;
    cmd.Model      = Identity();
    cmd.Opacity    = 1.f;
    r->Draws.push_back(cmd);
    return 1;
}

SR_API int SR_EndIsolate(SRRenderer* r)
{
    if (!r)
        return 0;
    DrawCmd cmd;
    cmd.Slot     = -1;
    cmd.IsIsoEnd = true;
    cmd.Model    = Identity();
    cmd.Opacity  = 1.f;
    r->Draws.push_back(cmd);
    return 1;
}

// The depth (canvas depth buffer value, 0..1) the finished isolated object is stamped into the canvas depth with when the camera's depth of field is on: its effects move the picture, so the depth of the
// original silhouette is not left behind. Call after SR_EndIsolate. Out of range = none.
SR_API void SR_SetLastDrawDepth(SRRenderer* r, float depth)
{
    if (!r || r->Draws.empty() || !r->Draws.back().IsIsoEnd)
        return;
    r->Draws.back().StampDepth = (depth >= 0.f && depth <= 1.f) ? depth : -1.f;
}

// Blend mode of the layer queued last (any SR_AddLayer* / SR_AddLayerText, or the end marker of an SR_BeginIsolate pair; a mesh / model draw itself cannot be marked: wrap it in the isolate pair).
// mode = the index of BlendModes.Names (0 = Normal, 1..22 see Shaders/BlendShaders.h). Out of range = Normal. The layer is drawn alone and mixed with what is under it by the mode.
SR_API void SR_SetLastDrawBlend(SRRenderer* r, int mode)
{
    if (!r || r->Draws.empty() || r->Draws.back().Mesh >= 0 || r->Draws.back().IsAdjust)
        return;
    r->Draws.back().Blend = (mode > 0 && mode <= 22) ? mode : 0;
}

SR_API void SR_SetLastDrawFlags(SRRenderer* r, int flags)
{
    if (!r || r->Draws.empty())
        return;
    DrawCmd& d = r->Draws.back();
    if (flags & 1)
        d.Alpha = 1.f;
    if (flags & 2)
        d.Depth = true;
    if (flags & 4)
        d.SoftDepth = true;
}

SR_API void SR_SetLastDrawTrackMatte(SRRenderer* r, int matteRole, int matteMode)
{
    if (!r || r->Draws.empty() || r->Draws.back().Mesh >= 0 || r->Draws.back().IsAdjust)
        return;
    r->Draws.back().MatteRole = matteRole == 1 ? 1 : -1;
    r->Draws.back().MatteMode = (matteMode > 0 && matteMode <= 4) ? matteMode : 0;
}

// Marks the layer queued last (any SR_AddLayer*) as carrying a chain of shader effects: it is drawn with the pixel shader of the chain. Meshes are left alone.
SR_API void SR_SetLastDrawEffects(SRRenderer* r, int count, const int* effects, const float* params, float time, float aspect)
{
    if (!r || r->Draws.empty() || r->Draws.back().Mesh >= 0)
        return;

    DrawCmd& d  = r->Draws.back();
    d.FxCount   = 0;
    if (!effects || count <= 0)
        return;

    count = std::min(count, kMaxFx);
    for (int i = 0; i < count; ++i)
    {
        d.FxIds[i] = effects[i];
        for (int k = 0; k < kFxFloats; ++k)
            d.FxParams[i][k] = params ? params[(i * kFxFloats) + k] : 0.f;
    }
    d.FxCount  = count;
    d.FxTime   = time;
    d.FxAspect = aspect > 0.f ? aspect : 1.f;
    d.FxMasks.reset(); // a new chain starts without masks: SR_SetLastDrawEffectMasks adds them
    d.FxExt.reset();   // ... and without extended parameters: SR_SetLastDrawEffectExtras adds them
}

// Floats one effect can take in total (floats 0..kFxFloats-1 travel with SR_SetLastDrawEffects, the rest with SR_SetLastDrawEffectExtras). The host compares it with ShaderEffectDefinition.TotalFloats.
SR_API int SR_EffectFloatLimit()
{
    return kFxTotalFloats;
}

// The EXTENDED parameters of the effects SR_SetLastDrawEffects just gave the layer (call it right after): extras = count x (kFxTotalFloats - kFxFloats) floats, floats kFxFloats .. kFxTotalFloats - 1 of every
// effect. Pass null (or do not call it) for a chain whose effects all fit in kFxFloats floats: then nothing extra is stored, uploaded or bound.
SR_API void SR_SetLastDrawEffectExtras(SRRenderer* r, int count, const float* extras)
{
    if (!r || r->Draws.empty() || r->Draws.back().Mesh >= 0)
        return;

    DrawCmd& d = r->Draws.back();
    d.FxExt.reset();
    if (!extras || count <= 0 || d.FxCount <= 0)
        return;

    count = std::min(std::min(count, d.FxCount), kMaxFx);
    auto data = std::make_shared<FxExtData>();
    std::fill(&data->V[0][0], &data->V[0][0] + (size_t)kMaxFx * kFxExtFloats, 0.f);
    std::copy(extras, extras + (size_t)count * kFxExtFloats, &data->V[0][0]);
    d.FxExt = std::move(data);
}

// ---- Stage 05: depth / matte pictures for the effects of a layer ----
// Wraps (once, then a lookup) the texture a decoder / still image handed over as the aux picture of a draw. Same three sources as a layer's own picture: a D3D12 decoder picture through its NT shared
// handle (sharedId = cache key, fence = the producer value its pixels are ready at), a D3D12 still image's ITexture*, a D3D11 texture of the shared device. Null when there is nothing to wrap.
// srcId: identity of the picture for the static result cache (0 = unknown), cross: the texture to put back in COMMON after the frame (a decoder picture).
static ITexture* ImportAuxTexture(SRRenderer* r, void* tex, void* shared, uint64_t sharedId, uint64_t fence, uint64_t& srcId, ITexture*& cross)
{
    srcId = 0;
    cross = nullptr;
    uint64_t   key      = 0;
    const bool viaShared = r->D12 && shared && sharedId != 0;
    if (viaShared)
        key = sharedId | (1ull << 63);
    else if (tex)
        key = (uint64_t)(uintptr_t)tex;
    else
        return nullptr;

    SRRenderer::AuxExtTex* hit = nullptr;
    for (SRRenderer::AuxExtTex& e : r->AuxExt)
        if (e.Key == key || (!viaShared && e.Tex.RawPtr() == tex)) { hit = &e; break; }

    if (!hit)
    {
        constexpr size_t kMaxAux = 96; // two per layer that uses depth / matte + up to 13 per layer with a time window (Stage 08): never a problem; a texture a draw of THIS frame points at is never dropped
        if (r->AuxExt.size() >= kMaxAux)
        {
            size_t victim = r->AuxExt.size();
            for (size_t i = 0; i < r->AuxExt.size(); ++i)
                if (r->AuxExt[i].LastFrame != r->FrameId && (victim == r->AuxExt.size() || r->AuxExt[i].LastFrame < r->AuxExt[victim].LastFrame))
                    victim = i;
            if (victim == r->AuxExt.size())
            {
                g_lastError = "Too many depth / matte pictures in one frame";
                return nullptr;
            }
            r->AuxExt.erase(r->AuxExt.begin() + victim);
        }

        SRRenderer::AuxExtTex e;
        e.Key = key;
        e.Gen = ++r->SrcCounter;
        if (viaShared)
        {
#ifdef _WIN32
            Microsoft::WRL::ComPtr<ID3D12Resource> res;
            const HRESULT hr = r->Dev12->GetD3D12Device()->OpenSharedHandle((HANDLE)shared, IID_PPV_ARGS(res.GetAddressOf()));
            if (FAILED(hr) || !res)
            {
                g_lastError = "Could not open the depth picture in D3D12 (HRESULT " + std::to_string((unsigned)hr) + ")";
                return nullptr;
            }
            r->Dev12->CreateTextureFromD3DResource(res.Get(), RESOURCE_STATE_COMMON, &e.Tex);
#else
            (void)shared;
            return nullptr;
#endif
        }
        else if (r->D12 || r->Vk)
        {
            e.Tex = RefCntAutoPtr<ITexture>(static_cast<ITexture*>(tex)); // a still image's ITexture* (AddRef()s it)
        }
#ifdef _WIN32
        else if (r->Shared && r->Dev11)
        {
            r->Dev11->CreateTexture2DFromD3DResource(static_cast<ID3D11Texture2D*>(tex), RESOURCE_STATE_UNDEFINED, &e.Tex);
        }
#endif
        if (!e.Tex || !e.Tex->GetDefaultView(TEXTURE_VIEW_SHADER_RESOURCE))
        {
            if (g_lastError.empty())
                g_lastError = "Diligent could not wrap the depth / matte picture";
            return nullptr;
        }
        r->AuxExt.push_back(std::move(e));
        hit = &r->AuxExt.back();
    }
    hit->LastFrame = r->FrameId;

    if (fence != 0)
        srcId = MixSrcId(hit->Gen, fence);
    else if ((r->D12 || r->Vk) && !viaShared)
        srcId = MixSrcId(hit->Gen, 0x5711ull); // a D3D12 still image or uploaded Vulkan aux frame is never written after it was made
    if (viaShared)
        cross = hit->Tex.RawPtr();
    return hit->Tex.RawPtr();
}

SR_API void* SR_UploadAuxPixels(SRRenderer* r, const void* pixels, int width, int height, int layout, uint64_t frameId)
{
    if (!r || !r->Device || !r->Ctx || !pixels || width <= 0 || height <= 0 || layout < SR_BGRA || layout > SR_I420 || frameId == 0)
        return nullptr;

    const uint64_t key = frameId | (1ull << 62);
    for (SRRenderer::AuxExtTex& e : r->AuxExt)
    {
        if (e.Key == key && e.Tex)
        {
            e.LastFrame = r->FrameId;
            return e.Tex.RawPtr();
        }
    }

    const uint8_t* srcBgra = nullptr;
    if (layout == SR_BGRA)
    {
        srcBgra = static_cast<const uint8_t*>(pixels);
    }
    else
    {
        const size_t pixelCount = (size_t)width * (size_t)height;
        r->AuxBgraScratch.resize(pixelCount * 4);
        uint8_t* dst = r->AuxBgraScratch.data();

        const int cw = (width + 1) / 2;
        const int ch = (height + 1) / 2;
        const uint8_t* yPlane = static_cast<const uint8_t*>(pixels);
        const uint8_t* uPlane = yPlane + pixelCount;
        const uint8_t* vPlane = (layout == SR_I420) ? (uPlane + (size_t)cw * (size_t)ch) : nullptr;
        const bool hd = height >= 720 || width >= 1280;

        for (int y = 0; y < height; ++y)
        {
            const uint8_t* yRow = yPlane + (size_t)y * (size_t)width;
            const int cy = std::min(y >> 1, ch - 1);
            const uint8_t* uRow = uPlane + (size_t)cy * (size_t)(layout == SR_NV12 ? cw * 2 : cw);
            const uint8_t* vRow = vPlane ? (vPlane + (size_t)cy * (size_t)cw) : nullptr;
            uint8_t* out = dst + (size_t)y * (size_t)width * 4;

            for (int x = 0; x < width; ++x)
            {
                const int cx = std::min(x >> 1, cw - 1);
                const int c = (int)yRow[x] - 16;
                const int d = (int)(layout == SR_NV12 ? uRow[cx * 2] : uRow[cx]) - 128;
                const int e = (int)(layout == SR_NV12 ? uRow[cx * 2 + 1] : vRow[cx]) - 128;

                int rCol, gCol, bCol;
                if (hd)
                {
                    rCol = (298 * c + 459 * e + 128) >> 8;
                    gCol = (298 * c - 55 * d - 136 * e + 128) >> 8;
                    bCol = (298 * c + 541 * d + 128) >> 8;
                }
                else
                {
                    rCol = (298 * c + 409 * e + 128) >> 8;
                    gCol = (298 * c - 100 * d - 208 * e + 128) >> 8;
                    bCol = (298 * c + 516 * d + 128) >> 8;
                }

                out[0] = (uint8_t)std::clamp(bCol, 0, 255);
                out[1] = (uint8_t)std::clamp(gCol, 0, 255);
                out[2] = (uint8_t)std::clamp(rCol, 0, 255);
                out[3] = 255;
                out += 4;
            }
        }
        srcBgra = r->AuxBgraScratch.data();
    }

    RefCntAutoPtr<ITexture> tex;
    constexpr size_t kMaxAux = 96;
    if (r->AuxExt.size() >= kMaxAux)
    {
        size_t victim = r->AuxExt.size();
        for (size_t i = 0; i < r->AuxExt.size(); ++i)
        {
            if (r->AuxExt[i].LastFrame != r->FrameId && (victim == r->AuxExt.size() || r->AuxExt[i].LastFrame < r->AuxExt[victim].LastFrame))
                victim = i;
        }
        if (victim == r->AuxExt.size())
        {
            g_lastError = "Too many depth / matte pictures in one frame";
            return nullptr;
        }
        if (r->AuxExt[victim].Tex)
        {
            const TextureDesc& vd = r->AuxExt[victim].Tex->GetDesc();
            if (vd.Type == RESOURCE_DIM_TEX_2D && vd.Width == (Uint32)width && vd.Height == (Uint32)height && vd.Format == TEX_FORMAT_BGRA8_UNORM)
                tex = std::move(r->AuxExt[victim].Tex);
        }
        r->AuxExt.erase(r->AuxExt.begin() + (ptrdiff_t)victim);
    }

    if (!tex)
    {
        TextureDesc td;
        td.Name      = "Sparky aux pixels";
        td.Type      = RESOURCE_DIM_TEX_2D;
        td.Width     = (Uint32)width;
        td.Height    = (Uint32)height;
        td.MipLevels = 1;
        td.Format    = TEX_FORMAT_BGRA8_UNORM;
        td.BindFlags = BIND_SHADER_RESOURCE;
        td.Usage     = USAGE_DEFAULT;
        r->Device->CreateTexture(td, nullptr, &tex);
        if (!tex || !tex->GetDefaultView(TEXTURE_VIEW_SHADER_RESOURCE))
        {
            if (g_lastError.empty())
                g_lastError = "Diligent could not create the aux pixel texture";
            return nullptr;
        }
    }

    {
        CtxLock ctxLock;
        Box box{0, (Uint32)width, 0, (Uint32)height};
        TextureSubResData sub;
        sub.pData  = srcBgra;
        sub.Stride = (Uint64)width * 4;
        r->Ctx->UpdateTexture(tex, 0, 0, box, sub, RESOURCE_STATE_TRANSITION_MODE_TRANSITION, RESOURCE_STATE_TRANSITION_MODE_TRANSITION);
    }

    SRRenderer::AuxExtTex entry;
    entry.Key       = key;
    entry.Gen       = ++r->SrcCounter;
    entry.LastFrame = r->FrameId;
    entry.Tex       = std::move(tex);
    r->AuxExt.push_back(std::move(entry));
    return r->AuxExt.back().Tex.RawPtr();
}

// Stage 05: gives the layer queued last the depth (and matte) picture of its SOURCE, for the effects of the layer that carry `sparky:depth` / `sparky:matte` (FetchDepth, FetchMatte, DepthNormal).
// flags: 1 = the depth picture is given (depth*), 2 = the matte is the alpha of the effects' input picture (roto cut-outs, keyed or PNG cut-out footage; nothing to give), 4 = a matte picture is given (matte*).
// Each picture comes in the way a layer's own picture does: a D3D12 decoder picture (shared handle + id + fence) or a texture pointer (a still's ITexture*, a D3D11 texture). The depth picture is the Depth
// panel's gray picture, 255 = nearest. Returns 1 when everything asked for is bound; 0 leaves the draw without aux (the effects see HasDepth() = 0). No effect on meshes; harmless on a draw without effects.
SR_API int SR_SetLastDrawAux(SRRenderer* r, int flags, void* depthTex, void* depthShared, uint64_t depthSharedId, uint64_t depthFence, void* matteTex, void* matteShared, uint64_t matteSharedId, uint64_t matteFence)
{
    if (!r || r->Draws.empty() || r->Draws.back().Mesh >= 0)
        return 0;
    DrawCmd& d = r->Draws.back();
    d.AuxFlags = 0;
    d.AuxDepth = d.AuxMatte = d.AuxCrossDepth = d.AuxCrossMatte = nullptr;
    d.AuxFence = 0;
    d.AuxSrcId = 0;
    if (!SparkyAuxEnabled())
        return 0; // SPARKYEDIT_FX_AUX=off: no draw gets aux, HasDepth() = 0 everywhere

    int got = flags & 2; // nothing to import for "the matte is the alpha"
    if (flags & 1)
    {
        uint64_t  sid   = 0;
        ITexture* cross = nullptr;
        if (ITexture* t = ImportAuxTexture(r, depthTex, depthShared, depthSharedId, depthFence, sid, cross))
        {
            d.AuxDepth      = t;
            d.AuxCrossDepth = cross;
            d.AuxFence      = std::max(d.AuxFence, depthFence);
            d.AuxSrcId      = sid;
            got |= 1;
        }
    }
    if (flags & 4)
    {
        uint64_t  sid   = 0;
        ITexture* cross = nullptr;
        if (ITexture* t = ImportAuxTexture(r, matteTex, matteShared, matteSharedId, matteFence, sid, cross))
        {
            d.AuxMatte      = t;
            d.AuxCrossMatte = cross;
            d.AuxFence      = std::max(d.AuxFence, matteFence);
            d.AuxSrcId      = d.AuxSrcId ? MixSrcId(d.AuxSrcId, sid) : (sid ? MixSrcId(0x4D41ull, sid) : 0);
            got |= 4;
        }
    }
    d.AuxFlags = got;
    return got == (flags & 7) ? 1 : 0;
}

// Stage 08: gives the layer queued last the clip's SOURCE pictures at the frames of its effects' time window (`sparky:time(a, b)`, FetchAt): `count` (2..13) pictures, the first is the frame `minOffset` (relative to the
// current frame), each in the way a layer's own picture comes (shared handle + id + fence for a D3D12 decoder picture, else a texture pointer). All or nothing: returns count when every picture was bound, 0 when the draw
// has none (the effects then see HasTemporal() = 0 and FetchAt returns their input). SPARKYEDIT_FX_TEMPORAL=off binds nothing; a window above the VRAM cap (SPARKYEDIT_FX_TEMPORAL_CAP_MB) is refused (the host trims it first).
static int SetTemporalImpl(SRRenderer* r, int clipId, const int64_t* keys, int count, int minOffset, void** tex, void** shared, const uint64_t* sharedIds, const uint64_t* fences)
{
    if (!r || r->Draws.empty() || r->Draws.back().Mesh >= 0)
        return 0;
    DrawCmd& d = r->Draws.back();
    d.TmpCount = 0;
    d.TmpArr   = nullptr;
    d.TmpFence = 0;
    d.TmpRing  = false;
    d.TmpClip  = 0;
    d.TmpNote.clear();
    for (int i = 0; i < DrawCmd::kMaxTmp; ++i)
    {
        d.TmpTex[i] = d.TmpCross[i] = nullptr;
        d.TmpKey[i] = 0;
    }
    if (!SparkyTemporalEnabled() || count < 2 || count > DrawCmd::kMaxTmp || !tex)
        return 0;

    for (int i = 0; i < count; ++i)
    {
        uint64_t  sid   = 0;
        ITexture* cross = nullptr;
        ITexture* t     = nullptr;
        if (tex[i] || !keys) // a slot without a picture is only allowed with a ring key (the picture is in the ring)
        {
            t = ImportAuxTexture(r, tex[i], shared ? shared[i] : nullptr, sharedIds ? sharedIds[i] : 0, fences ? fences[i] : 0, sid, cross);
            if (!t)
            {
                for (int k = 0; k < DrawCmd::kMaxTmp; ++k)
                    d.TmpTex[k] = d.TmpCross[k] = nullptr;
                d.TmpFence = 0;
                return 0;
            }
        }
        d.TmpTex[i]   = t;
        d.TmpCross[i] = cross;
        d.TmpFence    = std::max<uint64_t>(d.TmpFence, fences ? fences[i] : 0ull);
        if (keys)
            d.TmpKey[i] = keys[i];
    }
    d.TmpCount = count;
    d.TmpMin   = minOffset;
    d.TmpRing  = keys != nullptr;
    d.TmpClip  = clipId;
    return count;
}

SR_API int SR_SetLastDrawTemporal(SRRenderer* r, int count, int minOffset, void** tex, void** shared, const uint64_t* sharedIds, const uint64_t* fences)
{
    return SetTemporalImpl(r, 0, nullptr, count, minOffset, tex, shared, sharedIds, fences);
}

SR_API int SR_SetLastDrawTemporalRing(SRRenderer* r, int clipId, int count, int minOffset, const int64_t* keys, void** tex, void** shared, const uint64_t* sharedIds, const uint64_t* fences)
{
    if (!keys)
        return 0;
    return SetTemporalImpl(r, clipId, keys, count, minOffset, tex, shared, sharedIds, fences);
}

SR_API int SR_TemporalRingHas(SRRenderer* r, int clipId, int64_t key)
{
    if (!r)
        return 0;
    std::lock_guard<std::mutex> lock(r->TmpRingMutex);
    for (SRRenderer::TmpRingEntry& e : r->TmpRing)
    {
        if (e.Clip == clipId && e.Key == key && e.Tex)
        {
            e.LastRun = std::max(e.LastRun, r->TmpRun + 1); // the host is about to rely on it: it outlives the next render
            return 1;
        }
    }
    return 0;
}

// Gives the effects of the layer queued last (call SR_SetLastDrawEffects FIRST) their masks: where in the picture each effect shows (see SparkyMaskCoverage in Shaders/LayerShaders.h).
// masks: `count` x kMaskFloats floats, one header per effect in chain order (an effect without a mask has a header of zeros: mode 0 = none). points: `pointCount` vertices (x, y pairs, picture
// units 0..1, y down), the pool the Custom masks' headers point into by index (limited to kMaskPoolPoints). Without any mask, do not call it.
SR_API void SR_SetLastDrawEffectMasks(SRRenderer* r, int count, const float* masks, int pointCount, const float* points)
{
    if (!r || r->Draws.empty() || r->Draws.back().Mesh >= 0)
        return;
    DrawCmd& d = r->Draws.back();
    d.FxMasks.reset();
    if (d.FxCount <= 0 || !masks || count <= 0)
        return;

    auto data = std::make_shared<FxMaskData>();
    std::memset(data.get(), 0, sizeof(FxMaskData));
    count = std::min(std::min(count, d.FxCount), kMaxFx);
    for (int i = 0; i < count; ++i)
        for (int k = 0; k < kMaskFloats; ++k)
            data->M[i][k] = masks[(i * kMaskFloats) + k];
    pointCount = (points && pointCount > 0) ? std::min(pointCount, kMaskPoolPoints) : 0;
    for (int i = 0; i < pointCount; ++i)
    {
        data->Pts[i][0] = points[(i * 2)];
        data->Pts[i][1] = points[(i * 2) + 1];
    }
    data->PointCount = pointCount;
    d.FxMasks        = std::move(data);
}

// The compiler output of an effect that failed to build (empty when it is fine or not built yet). Copies at most `size` - 1 characters; returns the full length.
SR_API int SR_GetEffectError(SRRenderer* r, int effect, char* buffer, int size)
{
    if (!r)
        return 0;
    auto it = r->ShaderEffects.find(effect);
    if (it == r->ShaderEffects.end() || !it->second.Failed)
    {
        if (buffer && size > 0)
            buffer[0] = 0;
        return 0;
    }

    const std::string& e = it->second.Error;
    if (buffer && size > 0)
    {
        const int n = std::min<int>((int)e.size(), size - 1);
        std::memcpy(buffer, e.data(), (size_t)n);
        buffer[n] = 0;
    }
    return (int)e.size();
}

// ---- GPU text layers (glyph atlas + batched quads) ----

// Appends the 6 vertices of one text quad.
static void PushTextQuad(std::vector<TextVertex>& out, const SRTextQuad& q)
{
    const float u0   = q.Dst[0], v0 = q.Dst[1], u1 = q.Dst[2], v1 = q.Dst[3];
    const float mode = (float)(q.Channel & 0xFF);        // low byte: 0 solid, 1 fill, 2 outline, 3 shadow (CPU baked), 4 GPU shadow picture
    // Mode 4 samples the layer's shadow picture, which spans the same 0..1 as the quad itself: whatever Src the host sent, use the full picture.
    const bool  pic  = mode > 3.5f;
    const float su0  = pic ? 0.f : q.Src[0], sv0 = pic ? 0.f : q.Src[1], su1 = pic ? 1.f : q.Src[2], sv1 = pic ? 1.f : q.Src[3];
    const float pass = (float)((q.Channel >> 8) & 0xFF); // draw order inside the layer (depth offset in the 3D view)

    auto makeV = [&](float px, float py, float tx, float ty) {
        TextVertex v;
        v.Pos[0]   = px;
        v.Pos[1]   = py;
        v.UV[0]    = tx;
        v.UV[1]    = ty;
        v.Color[0] = q.Color[0];
        v.Color[1] = q.Color[1];
        v.Color[2] = q.Color[2];
        v.Color[3] = q.Color[3];
        v.Mode[0]  = mode;
        v.Mode[1]  = pass;
        v.Mode[2] = v.Mode[3] = 0.f;
        return v;
    };

    out.push_back(makeV(u0, v0, su0, sv0));
    out.push_back(makeV(u1, v0, su1, sv0));
    out.push_back(makeV(u1, v1, su1, sv1));
    out.push_back(makeV(u0, v0, su0, sv0));
    out.push_back(makeV(u1, v1, su1, sv1));
    out.push_back(makeV(u0, v1, su0, sv1));
}

SR_API int SR_TextAtlasSize(SRRenderer* r)
{
    if (!r || !r->TextAtlasTex || !r->TextPso || !r->TextSrb || !r->TextCb)
        return 0;
    return SRRenderer::kTextAtlasSize;
}

SR_API int SR_TextAtlasUpload(SRRenderer* r, int x, int y, int width, int height, const void* bgra, int stride)
{
    if (!r || !r->TextAtlasTex || !r->Ctx || g_deviceLost || r->DeviceLost || !bgra || width <= 0 || height <= 0 || stride < width * 4)
        return 0;
    if (x < 0 || y < 0 || x + width > SRRenderer::kTextAtlasSize || y + height > SRRenderer::kTextAtlasSize)
        return 0;

    CtxLock ctxLock;
    if (r->Shared || r->D12)
        r->Ctx->InvalidateState();

    Box box{(Uint32)x, (Uint32)(x + width), (Uint32)y, (Uint32)(y + height)};
    TextureSubResData sub;
    sub.pData  = bgra;
    sub.Stride = (Uint64)stride;
    r->Ctx->UpdateTexture(r->TextAtlasTex, 0, 0, box, sub, RESOURCE_STATE_TRANSITION_MODE_TRANSITION, RESOURCE_STATE_TRANSITION_MODE_TRANSITION);
    ++r->TextAtlasVer; // Stage 9: kept text pictures were drawn from the old atlas
    return 1;
}

SR_API int SR_AddLayerText(SRRenderer* r, int slotIndex, int width, int height, const SRTextQuad* quads, int count, const float* model, float opacity, int flags)
{
    if (!r || !r->TextPso || !r->TextSrb || !r->TextCb || !model || slotIndex < 0 || slotIndex > 64)
        return 0;
    if (count < 0 || (count > 0 && !quads))
        return 0;

    if ((int)r->Slots.size() <= slotIndex)
        r->Slots.resize(slotIndex + 1);

    const Uint32 firstVertex = (Uint32)r->FrameTextVertices.size();
    if (count > 0)
    {
        r->FrameTextVertices.reserve(r->FrameTextVertices.size() + (size_t)count * 6);
        for (int i = 0; i < count; ++i)
            PushTextQuad(r->FrameTextVertices, quads[i]);
        r->TextVbDirty = true;
    }

    DrawCmd cmd;
    cmd.Slot            = slotIndex;
    cmd.IsText          = true;
    cmd.TextOverlap     = (flags & 2) != 0;
    cmd.Depth           = (flags & 1) != 0;
    cmd.Alpha           = 1.f;
    cmd.TextWidth       = std::max(1, width);
    cmd.TextHeight      = std::max(1, height);
    cmd.TextFirstVertex = firstVertex;
    cmd.TextVertexCount = (Uint32)(count * 6);
    std::memcpy(cmd.Model.m, model, sizeof(float) * 16);
    cmd.Opacity = std::clamp(opacity, 0.f, 1.f);
    r->Draws.push_back(cmd);
    return 1;
}

// 1 when the renderer can draw text drop shadows on the GPU (SR_SetLastTextShadow). The host asks once and otherwise keeps baking shadows into the glyph atlas.
SR_API int SR_TextShadowSupported(SRRenderer* r)
{
    return (r && r->TsReady && r->TextPso && r->TextSrb && r->TextCb) ? 1 : 0;
}

// Gives the text layer queued last (SR_AddLayerText) a GPU drop shadow. `maskQuads` are the glyph quads whose union is the shadow's shape: SRTextQuad Channel 1 (atlas fill R)
// and 2 (atlas outline G) are both read, Color[3] is the letter's own alpha, Dst already includes the shadow's offset. They are never drawn as they are.
// blur = Gaussian sigma and spread = grow radius, both in layer pixels (the width / height given to SR_AddLayerText); scale = shadow picture pixels per layer pixel (2 = like the glyphs).
// The layer itself draws the finished shadow with one quad of Channel 4 (covering the whole layer, Src ignored) in its quad list, tinted by that quad's colour and alpha.
SR_API int SR_SetLastTextShadow(SRRenderer* r, const SRTextQuad* maskQuads, int count, float blur, float spread, float scale)
{
    if (!r || !r->TsReady || r->Draws.empty() || !r->Draws.back().IsText || count <= 0 || !maskQuads)
        return 0;
    DrawCmd& d = r->Draws.back();

    blur   = std::isfinite(blur) ? std::clamp(blur, 0.f, 400.f) : 0.f;
    spread = std::isfinite(spread) ? std::clamp(spread, 0.f, 400.f) : 0.f;
    scale  = std::isfinite(scale) ? std::clamp(scale, 0.25f, 4.f) : 2.f;

    // The cache key: everything that changes the picture (quads, their alpha, the layer size, the parameters). FNV-1a over the bit patterns.
    uint64_t h = 1469598103934665603ull;
    auto mix = [&](const void* p, size_t n) {
        const unsigned char* b = (const unsigned char*)p;
        for (size_t i = 0; i < n; ++i)
        {
            h ^= b[i];
            h *= 1099511628211ull;
        }
    };
    for (int i = 0; i < count; ++i)
    {
        mix(maskQuads[i].Dst, sizeof(float) * 4);
        mix(maskQuads[i].Src, sizeof(float) * 4);
        mix(&maskQuads[i].Color[3], sizeof(float));
    }
    mix(&count, sizeof(count));
    mix(&blur, sizeof(blur));
    mix(&spread, sizeof(spread));
    mix(&scale, sizeof(scale));
    mix(&d.TextWidth, sizeof(d.TextWidth));
    mix(&d.TextHeight, sizeof(d.TextHeight));
    if (h == 0)
        h = 1;

    d.ShadowFirstVertex = (Uint32)r->FrameTextVertices.size();
    r->FrameTextVertices.reserve(r->FrameTextVertices.size() + (size_t)count * 6);
    for (int i = 0; i < count; ++i)
    {
        SRTextQuad q = maskQuads[i];
        q.Channel    = 1; // the mask shader reads atlas R and G whatever the mode
        PushTextQuad(r->FrameTextVertices, q);
    }
    r->TextVbDirty = true;

    d.ShadowVertexCount = (Uint32)count * 6;
    d.ShadowBlur        = blur;
    d.ShadowSpread      = spread;
    d.ShadowScale       = scale;
    d.ShadowKey         = h;
    return 1;
}

// ---------------------------------------------------------------- GPU particles

SR_API int SR_ParticlesSupported(SRRenderer* r)
{
    return (r && r->ParticlesReady && r->ParticlePso[0] && r->ParticlePso[1]) ? 1 : 0;
}

SR_API int SR_ParticleStride()
{
    return (int)sizeof(SRParticle);
}

SR_API int SR_AddParticles(SRRenderer* r, const SRParticle* particles, int count, float softnessExponent, float wispiness, int additive, float opacity)
{
    if (!r || !r->ParticlesReady || !particles || count <= 0 || count > 100000)
        return 0;

    DrawCmd cmd;
    cmd.IsParticles  = true;
    cmd.PartFirst    = (Uint32)r->FrameParticles.size();
    cmd.PartCount    = (Uint32)count;
    cmd.PartExponent = std::clamp(softnessExponent, 0.05f, 16.f);
    cmd.PartWisp     = std::clamp(wispiness, 0.f, 1.f);
    cmd.PartAdditive = additive != 0;
    cmd.Opacity      = std::clamp(opacity, 0.f, 1.f);
    cmd.Alpha        = 1.f;
    r->FrameParticles.insert(r->FrameParticles.end(), particles, particles + count);
    r->Draws.push_back(cmd);
    return 1;
}

SR_API int SR_EmittersSupported(SRRenderer* r)
{
    return (r && r->ParticlesReady && r->EmittersReady && r->EmitterPso[0] && r->EmitterPso[1]) ? 1 : 0;
}

SR_API int SR_AddEmitter(SRRenderer* r, const SREmitter* emitter, float softnessExponent, float wispiness, int additive, float opacity)
{
    if (!r || !r->ParticlesReady || !r->EmittersReady || !emitter || emitter->Idx[1] == 0 || emitter->Idx[1] > 500000) // Stage 09: a picture emitter may be dense (was 100000)
        return 0;

    DrawCmd cmd;
    cmd.IsParticles  = true;
    cmd.EmitIndex    = (int)r->FrameEmitters.size();
    cmd.PartCount    = emitter->Idx[1];
    cmd.PartExponent = std::clamp(softnessExponent, 0.05f, 16.f);
    cmd.PartWisp     = std::clamp(wispiness, 0.f, 1.f);
    cmd.PartAdditive = additive != 0;
    cmd.Opacity      = std::clamp(opacity, 0.f, 1.f);
    cmd.Alpha        = 1.f;
    r->FrameEmitters.push_back(*emitter);
    r->Draws.push_back(cmd);
    return 1;
}

// Stage 10: 1 when the depth mesh pipeline could be built (SPARKYEDIT_FX_DEPTHMESH is not off and the grid vertex shader compiled). 0 = a depth mesh is drawn as the flat quad.
SR_API int SR_DepthGridSupported(SRRenderer* r)
{
    return (r && SparkyDepthMeshEnabled() && r->PsoDepthGrid && r->PsoDepth) ? 1 : 0;
}

// Stage 10: the layer queued last (SR_AddLayer*, a picture of the 3D scene) is drawn as a grid of cols x rows cells displaced along its normal. z has (cols + 1) * (rows + 1) values (row by row, picture top first),
// in the layer's own unit (the quad's x / y: the picture is 1 x 1 before the model matrix). idx = the triangles that stay (three vertex numbers each, row * (cols + 1) + col), or idxCount 0 = every cell is two
// triangles. Everything is copied. Returns 1 when queued; 0 leaves the flat quad (mesh / text / particle draw, wrong counts, too large a grid, non finite z, index out of range, no grid pipeline).
SR_API int SR_SetLastDrawDepthGrid(SRRenderer* r, int cols, int rows, const float* z, int zCount, const uint32_t* idx, int idxCount)
{
    if (!r || r->Draws.empty() || !z || !SparkyDepthMeshEnabled() || !r->PsoDepthGrid)
        return 0;
    DrawCmd& d = r->Draws.back();
    d.GridIndex = -1;
    if (d.Mesh >= 0 || d.IsText || d.IsAdjust || d.IsIsoBegin || d.IsIsoEnd || d.IsParticles || d.EmitIndex >= 0)
        return 0;
    if (cols < 1 || rows < 1 || cols > kDepthGridMaxCells || rows > kDepthGridMaxCells)
        return 0;
    const int64_t vertexCount = (int64_t)(cols + 1) * (int64_t)(rows + 1);
    if ((int64_t)zCount != vertexCount || idxCount < 0 || (idxCount > 0 && (!idx || idxCount % 3 != 0)))
        return 0;
    SRDepthGrid g;
    g.Cols = cols;
    g.Rows = rows;
    g.Z.assign(z, z + zCount);
    for (float v : g.Z)
    {
        if (!std::isfinite(v))
            return 0;
    }
    if (idxCount > 0)
    {
        g.Idx.assign(idx, idx + idxCount);
        for (uint32_t v : g.Idx)
        {
            if ((int64_t)v >= vertexCount)
                return 0;
        }
    }
    d.GridIndex = (int)r->FrameGrids.size();
    r->FrameGrids.push_back(std::move(g));
    return 1;
}

SR_API int SR_EmitterPicturesSupported(SRRenderer* r)
{
    return (r && r->EmittersReady && r->EmitterPicReady && r->EmitterPicPso[0] && r->EmitterPicPso[1]) ? 1 : 0;
}

// Stage 09: gives the emitter queued last (Idx[3] = 8) the picture it is born from. All or nothing: 0 = the emitter is drawn as a box. The colour picture comes in the way a layer's own picture does; depth / matte are optional
// (flags 4 / 8 of pic->AxisU[3]; 16 = the matte is the colour picture's alpha, nothing to bind). The pictures are decoder pictures of THIS frame: WaitProducers waits for their fences and SignalConsumers hands them back.
SR_API int SR_SetLastEmitterPicture(SRRenderer* r, const SREmitterPicture* pic, void* colorTex, void* colorShared, uint64_t colorSharedId, uint64_t colorFence,
                                    void* depthTex, void* depthShared, uint64_t depthSharedId, uint64_t depthFence, void* matteTex, void* matteShared, uint64_t matteSharedId, uint64_t matteFence)
{
    if (!r || !pic || r->Draws.empty() || !r->Draws.back().IsParticles || r->Draws.back().EmitIndex < 0)
        return 0;
    DrawCmd& d = r->Draws.back();
    d.PicIndex = -1;
    d.PicColor = d.PicCross = nullptr;
    d.AuxDepth = d.AuxMatte = d.AuxCrossDepth = d.AuxCrossMatte = nullptr;
    d.AuxFence = 0;
    if (!r->EmitterPicReady || !SparkyPicParticlesEnabled())
        return 0;

    uint64_t  sid   = 0;
    ITexture* cross = nullptr;
    ITexture* color = ImportAuxTexture(r, colorTex, colorShared, colorSharedId, colorFence, sid, cross);
    if (!color)
        return 0;
    d.PicColor = color;
    d.PicCross = cross;
    d.AuxFence = colorFence;

    const unsigned flags = (unsigned)(pic->AxisU[3] + 0.5f);
    if (flags & 4u)
    {
        ITexture* c2 = nullptr;
        ITexture* t  = ImportAuxTexture(r, depthTex, depthShared, depthSharedId, depthFence, sid, c2);
        if (!t) { d.PicColor = d.PicCross = nullptr; d.AuxFence = 0; return 0; }
        d.AuxDepth = t; d.AuxCrossDepth = c2; d.AuxFence = std::max(d.AuxFence, depthFence);
    }
    if (flags & 8u)
    {
        ITexture* c2 = nullptr;
        ITexture* t  = ImportAuxTexture(r, matteTex, matteShared, matteSharedId, matteFence, sid, c2);
        if (!t) { d.PicColor = d.PicCross = nullptr; d.AuxDepth = d.AuxCrossDepth = nullptr; d.AuxFence = 0; return 0; }
        d.AuxMatte = t; d.AuxCrossMatte = c2; d.AuxFence = std::max(d.AuxFence, matteFence);
    }
    d.PicIndex = (int)r->FramePictures.size();
    r->FramePictures.push_back(*pic);
    return 1;
}
