// Frame/EffectTextures.cpp: the IMAGE SETS of shader effects (the "textures" of a .speffect).
//
// An effect that needs images (paper, grain, lens dirt, LUTs ...) names a folder of PNGs; the host decodes the folder ONCE and hands the pixels to SR_SetEffectTextureSet, which builds ONE GPU texture
// ARRAY (a slice per image, a full mip chain, immutable) and keeps it for the life of the renderer. The effect's HLSL sees it as g_FxTex0..7 (see kPSTransitionHead / "Effect image sets" in
// Shaders/LayerShaders.h). Nothing is decoded, uploaded or drawn extra while playing: a sample is one hardware filtered fetch inside the effect's own pass.
//
// How the textures reach the shaders:
//   * g_FxTex0..7 are declared in the shared head of every layer-layout shader and kept alive there (SparkyFxKeep), so every pipeline that shares the layer layout (layer, effect, transition, blur) has them.
//   * They are DYNAMIC variables (FxApplyLayout), so a set can be loaded or replaced at any time: RebindFxTextures sets the new view into every binding that is alive. No pipeline is rebuilt.
//   * Every binding of that layout is made with CreateLayerSrb, which binds the current sets (or a 1x1 placeholder) at once and remembers the binding.
#include "Internal/RendererContext.h"
#include "Frame/HalfFloat.h"
#include "Shaders/SparkyStdUse.h"

#include <algorithm>
#include <cmath>
#include <cstdint>
#include <string>
#include <vector>

namespace
{
    const char* const kFxNames[SRRenderer::kFxTexSets] = {"g_FxTex0", "g_FxTex1", "g_FxTex2", "g_FxTex3", "g_FxTex4", "g_FxTex5", "g_FxTex6", "g_FxTex7"};

    constexpr int kFxMaxSide   = 8192;
    constexpr int kFxMaxLayers = 2048; // the D3D limit of an array texture

    // sRGB <-> linear for averaging colour images (the mip chain of a gray relief is averaged as is: its values are the relief, not light)
    float SrgbToLinear(float c)
    {
        return c <= 0.04045f ? c / 12.92f : std::pow((c + 0.055f) / 1.055f, 2.4f);
    }

    uint8_t LinearToSrgb8(float c)
    {
        c       = std::min(std::max(c, 0.f), 1.f);
        float s = c <= 0.0031308f ? c * 12.92f : 1.055f * std::pow(c, 1.f / 2.4f) - 0.055f;
        return (uint8_t)std::lround(s * 255.f);
    }

    struct Mip
    {
        int                  W = 0, H = 0;
        std::vector<uint8_t> Px; // W * H * channels
    };

    // One 2x2 box reduction (odd sizes: the last row / column is read twice, i.e. clamped). srgb: the colour channels are averaged in linear light, alpha as is.
    void Reduce(const Mip& src, Mip& dst, int ch, bool srgb, const float* lut)
    {
        dst.W = std::max(1, src.W / 2);
        dst.H = std::max(1, src.H / 2);
        dst.Px.resize((size_t)dst.W * (size_t)dst.H * (size_t)ch);
        for (int y = 0; y < dst.H; ++y)
        {
            const int y0 = std::min(2 * y, src.H - 1), y1 = std::min(2 * y + 1, src.H - 1);
            for (int x = 0; x < dst.W; ++x)
            {
                const int x0 = std::min(2 * x, src.W - 1), x1 = std::min(2 * x + 1, src.W - 1);
                for (int c = 0; c < ch; ++c)
                {
                    const uint8_t a = src.Px[((size_t)y0 * src.W + x0) * ch + c], b = src.Px[((size_t)y0 * src.W + x1) * ch + c];
                    const uint8_t d = src.Px[((size_t)y1 * src.W + x0) * ch + c], e = src.Px[((size_t)y1 * src.W + x1) * ch + c];
                    uint8_t       o;
                    if (srgb && c < 3)
                        o = LinearToSrgb8((lut[a] + lut[b] + lut[d] + lut[e]) * 0.25f);
                    else
                        o = (uint8_t)((a + b + d + e + 2) >> 2);
                    dst.Px[((size_t)y * dst.W + x) * ch + c] = o;
                }
            }
        }
    }

    // Stage 04: the same reduction for R16F / RGBA16F images (HDR plates), averaged as floats, UNCLAMPED, so values above 1.0 survive the mip chain.
    struct Mip16
    {
        int                   W = 0, H = 0;
        std::vector<uint16_t> Px;
    };

    void Reduce16(const Mip16& src, Mip16& dst, int ch)
    {
        dst.W = std::max(1, src.W / 2);
        dst.H = std::max(1, src.H / 2);
        dst.Px.resize((size_t)dst.W * (size_t)dst.H * (size_t)ch);
        for (int y = 0; y < dst.H; ++y)
        {
            const int y0 = std::min(2 * y, src.H - 1), y1 = std::min(2 * y + 1, src.H - 1);
            for (int x = 0; x < dst.W; ++x)
            {
                const int x0 = std::min(2 * x, src.W - 1), x1 = std::min(2 * x + 1, src.W - 1);
                for (int c = 0; c < ch; ++c)
                {
                    const float a = HalfToFloat(src.Px[((size_t)y0 * src.W + x0) * ch + c]), b = HalfToFloat(src.Px[((size_t)y0 * src.W + x1) * ch + c]);
                    const float d = HalfToFloat(src.Px[((size_t)y1 * src.W + x0) * ch + c]), e = HalfToFloat(src.Px[((size_t)y1 * src.W + x1) * ch + c]);
                    dst.Px[((size_t)y * dst.W + x) * ch + c] = FloatToHalf((a + b + d + e) * 0.25f);
                }
            }
        }
    }
} // namespace

// ------------------------------------------------------------------------------------------------ layout

void FxApplyLayout(PipelineResourceLayoutDesc& layout)
{
    static const ShaderResourceVariableDesc vars[] = {
        {SHADER_TYPE_PIXEL, "g_FxTex0", SHADER_RESOURCE_VARIABLE_TYPE_DYNAMIC},
        {SHADER_TYPE_PIXEL, "g_FxTex1", SHADER_RESOURCE_VARIABLE_TYPE_DYNAMIC},
        {SHADER_TYPE_PIXEL, "g_FxTex2", SHADER_RESOURCE_VARIABLE_TYPE_DYNAMIC},
        {SHADER_TYPE_PIXEL, "g_FxTex3", SHADER_RESOURCE_VARIABLE_TYPE_DYNAMIC},
        {SHADER_TYPE_PIXEL, "g_FxTex4", SHADER_RESOURCE_VARIABLE_TYPE_DYNAMIC},
        {SHADER_TYPE_PIXEL, "g_FxTex5", SHADER_RESOURCE_VARIABLE_TYPE_DYNAMIC},
        {SHADER_TYPE_PIXEL, "g_FxTex6", SHADER_RESOURCE_VARIABLE_TYPE_DYNAMIC},
        {SHADER_TYPE_PIXEL, "g_FxTex7", SHADER_RESOURCE_VARIABLE_TYPE_DYNAMIC},
        {SHADER_TYPE_PIXEL, "g_AuxDepth", SHADER_RESOURCE_VARIABLE_TYPE_DYNAMIC}, // Stage 05: bound per draw (BindDrawAux), the placeholder otherwise
        {SHADER_TYPE_PIXEL, "g_AuxMatte", SHADER_RESOURCE_VARIABLE_TYPE_DYNAMIC},
        {SHADER_TYPE_PIXEL, "g_AuxTime", SHADER_RESOURCE_VARIABLE_TYPE_DYNAMIC}, // Stage 08: the time window of the draw (BindTemporal), the placeholder otherwise
        {SHADER_TYPE_PIXEL, "g_AuxBackdrop", SHADER_RESOURCE_VARIABLE_TYPE_DYNAMIC}, // Stage 07: the canvas under the layer, bound by the draw that asked (BindBackdrop), the placeholder otherwise
        {SHADER_TYPE_PIXEL, "g_FxPX", SHADER_RESOURCE_VARIABLE_TYPE_DYNAMIC}, // extended effect parameters (floats 16.. of an effect): one structured buffer, bound by BindFxTextures, written by UploadFxExt
    };
    layout.Variables    = vars;
    layout.NumVariables = (Uint32)(sizeof(vars) / sizeof(vars[0]));
}

// ------------------------------------------------------------------------------------------------ extended effect parameters

// The structured buffer behind g_FxPX: kMaxFx effect slots x kFxExtVec4 float4. It is created once and never replaced, so a binding that holds it never goes stale.
bool SRRenderer::EnsureFxExtBuf()
{
    if (FxExtBuf)
        return true;
    if (!Device)
        return false;
    BufferDesc bd;
    bd.Name              = "Sparky effect extended parameters";
    bd.Usage             = USAGE_DYNAMIC;
    bd.BindFlags         = BIND_SHADER_RESOURCE;
    bd.CPUAccessFlags    = CPU_ACCESS_WRITE;
    bd.Mode              = BUFFER_MODE_STRUCTURED;
    bd.ElementByteStride = (Uint32)(4 * sizeof(float));
    bd.Size              = (Uint64)kMaxFx * (Uint64)kFxExtVec4 * bd.ElementByteStride;
    Device->CreateBuffer(bd, nullptr, &FxExtBuf);
    if (FxExtBuf)
        TouchFxExt();
    return FxExtBuf != nullptr;
}

// A dynamic buffer that a binding holds must have been mapped in the current frame before a draw commits that binding (the engine resolves its GPU address at commit; without a map there is none or a stale one).
// EVERY binding of the layer layout holds g_FxPX, also the draws that never read it, so the renderer maps it once at the start of every frame: nothing is written, the shader reads nothing from this allocation.
void SRRenderer::TouchFxExt()
{
    if (!FxExtBuf || !Ctx)
        return;
    MapHelper<float> touch(Ctx, FxExtBuf, MAP_WRITE, MAP_FLAG_DISCARD);
    (void)touch;
}

// The extended parameters of the effects one draw (or one pass of it) runs, in SLOT order: slot s of the shader's own numbering (g_FxP[4 * s] .. , EffectInput.extBase = s * kFxExtVec4) reads the floats
// 16.. of chain effect effectBySlot[s]. Right before CommitShaderResources of the draw. Does nothing for a draw without extended parameters (DrawCmd::FxExt null): no map, no copy, no binding change.
// Only the slots the draw uses are written: the shader never reads a slot beyond its pass.
void SRRenderer::UploadFxExt(const DrawCmd& d, const int* effectBySlot, int slotCount)
{
    if (!d.FxExt || !effectBySlot || slotCount <= 0 || !EnsureFxExtBuf() || !Ctx)
        return;
    slotCount = std::min(slotCount, kMaxFx);
    MapHelper<float> mapped(Ctx, FxExtBuf, MAP_WRITE, MAP_FLAG_DISCARD);
    float* const     dst = static_cast<float*>(mapped);
    if (!dst)
        return;
    for (int s = 0; s < slotCount; ++s)
    {
        const int e  = effectBySlot[s];
        float*    to = dst + (size_t)s * (size_t)kFxExtFloats;
        if (e < 0 || e >= kMaxFx)
        {
            std::fill(to, to + kFxExtFloats, 0.f);
            continue;
        }
        std::copy(d.FxExt->V[e], d.FxExt->V[e] + kFxExtFloats, to);
    }
}

void SRRenderer::UploadTransExt(const TransExtData& ext)
{
    if (!EnsureFxExtBuf() || !Ctx)
        return;
    MapHelper<float> mapped(Ctx, FxExtBuf, MAP_WRITE, MAP_FLAG_DISCARD);
    float* const     dst = static_cast<float*>(mapped);
    if (!dst)
        return;
    std::copy(ext.V + kFxFloats, ext.V + kFxTotalFloats, dst);
}

// ------------------------------------------------------------------------------------------------ placeholder + bindings

// 1x1x1 R8 array bound to every set that holds no images: a dynamic variable must always hold something, and the effect's HLSL tells "no images" by FxTexSize() = 1.
bool SRRenderer::EnsureFxDummy()
{
    if (FxDummy)
        return true;
    TextureDesc td;
    td.Name      = "Sparky effect image set (empty)";
    td.Type      = RESOURCE_DIM_TEX_2D_ARRAY;
    td.Width     = 1;
    td.Height    = 1;
    td.ArraySize = 1;
    td.MipLevels = 1;
    td.Format    = TEX_FORMAT_R8_UNORM;
    td.BindFlags = BIND_SHADER_RESOURCE;
    td.Usage     = USAGE_IMMUTABLE;
    uint8_t           zero = 0;
    TextureSubResData sub;
    sub.pData  = &zero;
    sub.Stride = 1;
    TextureData init;
    init.pSubResources   = &sub;
    init.NumSubresources = 1;
    Device->CreateTexture(td, &init, &FxDummy);
    return FxDummy != nullptr;
}

void SRRenderer::BindFxTextures(IShaderResourceBinding* srb)
{
    if (!srb || !EnsureFxDummy())
        return;
    for (int i = 0; i < kFxTexSets; ++i)
    {
        ITexture* t = FxTex[i] ? FxTex[i].RawPtr() : FxDummy.RawPtr();
        if (IShaderResourceVariable* v = srb->GetVariableByName(SHADER_TYPE_PIXEL, kFxNames[i]))
            v->Set(t->GetDefaultView(TEXTURE_VIEW_SHADER_RESOURCE));
    }
    BindAux(srb, nullptr, nullptr); // Stage 05: depth / matte placeholders (a draw with real ones binds them just before it)
    BindBackdrop(srb, nullptr);     // Stage 07: the backdrop placeholder (the draw that has one binds it just before it)
    BindTemporal(srb, nullptr);     // Stage 08: the time window placeholder
    if (EnsureFxExtBuf())           // extended effect parameters: the one structured buffer every binding shares (never replaced, see EnsureFxExtBuf)
    {
        if (IShaderResourceVariable* v = srb->GetVariableByName(SHADER_TYPE_PIXEL, "g_FxPX"))
            v->Set(FxExtBuf->GetDefaultView(BUFFER_VIEW_SHADER_RESOURCE));
    }
}

// Stage 05: g_AuxDepth / g_AuxMatte of one binding. null = the 1x1 placeholder (FxDummy is an array: the layer's own Dummy, R8 2D, is used). HasDepth() (g_TParams.x) says whether the picture means anything.
void SRRenderer::BindAux(IShaderResourceBinding* srb, ITexture* depth, ITexture* matte)
{
    if (!srb || !Dummy)
        return;
    ITextureView* dv = (depth ? depth : Dummy.RawPtr())->GetDefaultView(TEXTURE_VIEW_SHADER_RESOURCE);
    ITextureView* mv = (matte ? matte : Dummy.RawPtr())->GetDefaultView(TEXTURE_VIEW_SHADER_RESOURCE);
    if (IShaderResourceVariable* v = srb->GetVariableByName(SHADER_TYPE_PIXEL, "g_AuxDepth"))
        v->Set(dv);
    if (IShaderResourceVariable* v = srb->GetVariableByName(SHADER_TYPE_PIXEL, "g_AuxMatte"))
        v->Set(mv);
}

// Stage 07: g_AuxBackdrop of one binding. null = the 1x1 placeholder (HasBackdrop() = g_TParams.z says whether the picture means anything). The draw that has a backdrop binds it right before CommitShaderResources
// and puts the placeholder back after Draw: the backdrop texture is rewritten by the next capture and must not stay referenced by a binding other draws share.
void SRRenderer::BindBackdrop(IShaderResourceBinding* srb, ITexture* backdrop)
{
    if (!srb || !Dummy)
        return;
    if (IShaderResourceVariable* v = srb->GetVariableByName(SHADER_TYPE_PIXEL, "g_AuxBackdrop"))
        v->Set((backdrop ? backdrop : Dummy.RawPtr())->GetDefaultView(TEXTURE_VIEW_SHADER_RESOURCE));
}

// The draw's own depth / matte pictures, right before it is committed. Only a draw that asked (AuxFlags & 5) touches its binding; SPARKYEDIT_FX_AUX=off binds nothing (HasDepth() stays 0).
// Stage 08: g_AuxTime of one binding (null = the 1x1 placeholder: FxDummy is an R8 texture array, HasTemporal() = g_TParams.w says whether the frames mean anything).
void SRRenderer::BindTemporal(IShaderResourceBinding* srb, ITexture* frames)
{
    if (!srb || !EnsureFxDummy())
        return;
    ITexture* t = frames ? frames : FxDummy.RawPtr();
    if (IShaderResourceVariable* v = srb->GetVariableByName(SHADER_TYPE_PIXEL, "g_AuxTime"))
        v->Set(t->GetDefaultView(TEXTURE_VIEW_SHADER_RESOURCE));
}

void SRRenderer::BindDrawAux(IShaderResourceBinding* srb, const DrawCmd& d)
{
    if (d.TmpArr && d.TmpCount > 0)
        BindTemporal(srb, d.TmpArr); // Stage 08: the draw's time window goes in and out with its aux pictures
    if ((d.AuxFlags & 5) == 0 || !SparkyAuxEnabled())
        return;
    BindAux(srb, (d.AuxFlags & 1) ? d.AuxDepth : nullptr, (d.AuxFlags & 4) ? d.AuxMatte : nullptr);
}

void SRRenderer::ClearDrawAux(IShaderResourceBinding* srb, const DrawCmd& d)
{
    if (d.TmpArr && d.TmpCount > 0)
        BindTemporal(srb, nullptr);
    if ((d.AuxFlags & 5) == 0 || !SparkyAuxEnabled())
        return;
    BindAux(srb, nullptr, nullptr);
}

void SRRenderer::RebindFxTextures()
{
    FxPruneSrbs();
    for (RefCntAutoPtr<IShaderResourceBinding>& srb : FxSrbs)
        BindFxTextures(srb);
}

// Drops the bindings nobody but this list holds (their slot, pool entry or blur work was released): GetNumStrongRefs is a virtual call on the reference counters, no engine code is linked for it.
void SRRenderer::FxPruneSrbs()
{
    FxSrbs.erase(std::remove_if(FxSrbs.begin(), FxSrbs.end(),
                                [](RefCntAutoPtr<IShaderResourceBinding>& s) { return !s || s->GetReferenceCounters()->GetNumStrongRefs() <= 1; }),
                 FxSrbs.end());
}

// The one way to make a binding of the layer layout: the shared resource layout of the layer, effect, transition and blur pipelines includes g_FxTex0..7, and they all need a value from the start.
void SRRenderer::CreateLayerSrb(IPipelineState* pso, RefCntAutoPtr<IShaderResourceBinding>& out)
{
    out.Release();
    if (!pso)
        return;
    pso->CreateShaderResourceBinding(&out, true);
    if (!out)
        return;
    BindFxTextures(out);

    if (FxSrbs.size() >= FxSrbsCompactAt)
    {
        FxPruneSrbs();
        FxSrbsCompactAt = std::max<size_t>(64, FxSrbs.size() * 2); // only bindings that are really alive stay
    }
    FxSrbs.push_back(out);
}

// ------------------------------------------------------------------------------------------------ the C API

// The images of one set -> one GPU texture ARRAY, immutable.
//   format 0: 8 bit per channel (channels 1 = R8, 4 = RGBA8, srgb: RGBA8_UNORM_SRGB). format 1: 16 bit FLOAT per channel (R16F / RGBA16F), `pixels` holds IEEE halves, unclamped HDR, srgb ignored.
//   flags bit 0: NO MIP CHAIN (LUT strips: a lower level would blend neighbouring slices of the strip).
// Returns 1 on success. A set that cannot be built leaves the previous content of the slot untouched and sets the last error. pixels = null or layers = 0 clears the slot.
SR_API int SR_SetEffectTextureSetEx(SRRenderer* r, int set, int width, int height, int layers, int channels, int format, const void* pixels, int srgb, int flags)
{
    if (!r || !r->Device || set < 0 || set >= SRRenderer::kFxTexSets)
    {
        g_lastError = "SR_SetEffectTextureSetEx: bad renderer or set index";
        return 0;
    }
    if (!pixels || layers <= 0)
    {
        r->FxTex[set].Release();
        r->RebindFxTextures();
        ++r->EffectEpoch;
        return 1;
    }
    if (width < 1 || height < 1 || width > kFxMaxSide || height > kFxMaxSide || layers > kFxMaxLayers || (channels != 1 && channels != 4) || (format != 0 && format != 1))
    {
        g_lastError = "SR_SetEffectTextureSetEx: unsupported size, layer count, channel count or format";
        return 0;
    }
    if (!r->EnsureFxDummy())
    {
        g_lastError = "SR_SetEffectTextureSetEx: could not create the placeholder texture";
        return 0;
    }

    const bool           isHalf = format == 1;
    const bool           isSrgb = !isHalf && srgb != 0 && channels == 4;
    const TEXTURE_FORMAT fmt    = isHalf ? (channels == 1 ? TEX_FORMAT_R16_FLOAT : TEX_FORMAT_RGBA16_FLOAT) : (channels == 1 ? TEX_FORMAT_R8_UNORM : (isSrgb ? TEX_FORMAT_RGBA8_UNORM_SRGB : TEX_FORMAT_RGBA8_UNORM));
    const size_t         bytesPerChannel = isHalf ? 2 : 1;

    int levels = 1;
    if ((flags & 1) == 0)
        for (int m = std::max(width, height); m > 1; m >>= 1)
            ++levels;

    std::vector<Mip>   mips8; // subresource index = mip + slice * levels
    std::vector<Mip16> mips16;
    const size_t       sliceValues = (size_t)width * (size_t)height * (size_t)channels;
    try
    {
        if (isHalf)
        {
            const uint16_t* src = static_cast<const uint16_t*>(pixels);
            mips16.resize((size_t)layers * (size_t)levels);
            for (int l = 0; l < layers; ++l)
            {
                Mip16& m0 = mips16[(size_t)l * levels];
                m0.W      = width;
                m0.H      = height;
                m0.Px.assign(src + (size_t)l * sliceValues, src + (size_t)(l + 1) * sliceValues);
                for (int k = 1; k < levels; ++k)
                    Reduce16(mips16[(size_t)l * levels + k - 1], mips16[(size_t)l * levels + k], channels);
            }
        }
        else
        {
            const uint8_t* src = static_cast<const uint8_t*>(pixels);
            float          lut[256];
            for (int i = 0; i < 256; ++i)
                lut[i] = SrgbToLinear((float)i / 255.f);
            mips8.resize((size_t)layers * (size_t)levels);
            for (int l = 0; l < layers; ++l)
            {
                Mip& m0 = mips8[(size_t)l * levels];
                m0.W    = width;
                m0.H    = height;
                m0.Px.assign(src + (size_t)l * sliceValues, src + (size_t)(l + 1) * sliceValues);
                for (int k = 1; k < levels; ++k)
                    Reduce(mips8[(size_t)l * levels + k - 1], mips8[(size_t)l * levels + k], channels, isSrgb, lut);
            }
        }
    }
    catch (const std::exception&)
    {
        g_lastError = "SR_SetEffectTextureSetEx: out of memory building the mip chain";
        return 0;
    }

    const size_t                   count = isHalf ? mips16.size() : mips8.size();
    std::vector<TextureSubResData> subs(count);
    for (size_t i = 0; i < count; ++i)
    {
        subs[i].pData  = isHalf ? (const void*)mips16[i].Px.data() : (const void*)mips8[i].Px.data();
        subs[i].Stride = (Uint64)(isHalf ? mips16[i].W : mips8[i].W) * (Uint64)channels * (Uint64)bytesPerChannel;
    }

    TextureDesc td;
    td.Name      = "Sparky effect image set";
    td.Type      = RESOURCE_DIM_TEX_2D_ARRAY;
    td.Width     = (Uint32)width;
    td.Height    = (Uint32)height;
    td.ArraySize = (Uint32)layers;
    td.MipLevels = (Uint32)levels;
    td.Format    = fmt;
    td.BindFlags = BIND_SHADER_RESOURCE;
    td.Usage     = USAGE_IMMUTABLE;
    TextureData init;
    init.pSubResources   = subs.data();
    init.NumSubresources = (Uint32)subs.size();

    RefCntAutoPtr<ITexture> tex;
    r->Device->CreateTexture(td, &init, &tex);
    if (!tex)
    {
        g_lastError = "SR_SetEffectTextureSetEx: Diligent could not create the texture array";
        return 0;
    }

    r->FxTex[set] = tex;
    r->RebindFxTextures();
    ++r->EffectEpoch; // anything the static result cache kept was made with the old images
    return 1;
}

// The original export, unchanged for callers (8 bit, full mip chain). A new exe with an old DLL gets EntryPointNotFoundException on the Ex export and falls back to this one (DiligentRenderer.UploadImageSet).
SR_API int SR_SetEffectTextureSet(SRRenderer* r, int set, int width, int height, int layers, int channels, const unsigned char* pixels, int srgb)
{
    return SR_SetEffectTextureSetEx(r, set, width, height, layers, channels, 0, pixels, srgb, 0);
}
