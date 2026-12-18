// Pipelines/EffectPipeline.cpp: the pipelines of the shader effects (the Effects panel). An effect is a piece of HLSL the host registers by index (SR_RegisterEffectShader);
// a layer carries a chain of up to kMaxFx of them (SR_SetLastDrawEffects). The chain is split into PASSES (Frame/ChainPlanner.h): an effect that calls Fetch starts a pass, the effects that only use
// their own pixel are fused into the pass in front of them. One pipeline is built per PASS (the effects of the pass in order + its variant), asynchronously in the viewer (Stage 8). Fetch(uv) inside
// an effect is the INPUT picture of its pass; no effect ever runs another effect. Every effect is wrapped so that its names cannot clash with the ones of another effect in the chain: its entry point Effect becomes EffectN and
// every function / struct / constant it defines at file level gets a prefix (done with #define / #undef around the source, so only whole identifiers are touched).
// An effect that does not compile is remembered as failed (SR_GetEffectError says why) and is left out of every chain: a bad file never takes the renderer down, the clip is drawn without it.
#include "Internal/RendererContext.h"
#include "Shaders/LayerShaders.h"
#include "Shaders/SparkyStdUse.h"
#include "Shaders/MultiPassShaders.h"

#include <cctype>
#include <chrono>
#include <cstdio>
#include <cstdlib>
#include <set>
#include <string>
#include <vector>

namespace
{
    // Stage 8: milliseconds on a steady clock (compile times of the pipelines)
    double NowMs()
    {
        using namespace std::chrono;
        return duration<double, std::milli>(steady_clock::now().time_since_epoch()).count();
    }

    // HLSL words that can precede a name in a definition but are no name themselves (so "return foo(" at file level is never taken for a function)
    bool IsKeyword(const std::string& s)
    {
        static const std::set<std::string> words = {"if", "else", "for", "while", "do", "switch", "case", "return", "break", "continue", "discard", "struct", "cbuffer", "static", "const", "uniform",
                                                    "in", "out", "inout", "float", "float2", "float3", "float4", "int", "uint", "bool", "half", "void", "main", "Fetch", "Effect",
                                                    "Texture2D", "SamplerState", "float2x2", "float3x3", "float4x4", "min16float", "double", "precise", "row_major", "column_major", "inline"};
        return words.count(s) != 0;
    }

    // The names an effect defines at file level (brace depth 0): functions, structs, and `static` / `const` variables. Comments are skipped.
    std::vector<std::string> FileLevelNames(const std::string& src)
    {
        // 1. blank out comments (keeping the line structure) so that braces and names inside them do not count
        std::string clean = src;
        for (size_t i = 0; i < clean.size(); ++i)
        {
            if (clean[i] == '/' && i + 1 < clean.size() && clean[i + 1] == '/')
            {
                while (i < clean.size() && clean[i] != '\n')
                    clean[i++] = ' ';
            }
            else if (clean[i] == '/' && i + 1 < clean.size() && clean[i + 1] == '*')
            {
                size_t end = clean.find("*/", i + 2);
                end        = end == std::string::npos ? clean.size() : end + 2;
                for (; i < end; ++i)
                {
                    if (clean[i] != '\n')
                        clean[i] = ' ';
                }
                --i;
            }
        }

        // 2. keep only what sits at depth 0 (the text between a definition's header and its braces is kept, the bodies are replaced by ';')
        std::string top;
        int         depth = 0;
        for (char c : clean)
        {
            if (c == '{')
            {
                if (depth == 0)
                    top += " {BODY} ";
                ++depth;
            }
            else if (c == '}')
            {
                depth = depth > 0 ? depth - 1 : 0;
            }
            else if (depth == 0)
            {
                top += c;
            }
        }

        std::vector<std::string> names;
        std::set<std::string>    seen;
        auto add = [&](const std::string& n) {
            if (!n.empty() && !IsKeyword(n) && seen.insert(n).second)
                names.push_back(n);
        };

        // Hand written scanner instead of std::regex: MSVC's std::regex recurses once per character, so a long run of text (the blanked comments of a long shader
        // such as paper.hlsl are thousands of spaces) threw regex_error(error_stack), the frame was abandoned and the picture stayed black.
        struct Tok { std::string text; bool ident; };
        std::vector<Tok> toks;
        for (size_t i = 0; i < top.size();)
        {
            const unsigned char c = (unsigned char)top[i];
            if (std::isspace(c)) { ++i; continue; }
            if (std::isalpha(c) || c == '_')
            {
                size_t j = i + 1;
                while (j < top.size() && (std::isalnum((unsigned char)top[j]) || top[j] == '_')) ++j;
                toks.push_back({top.substr(i, j - i), true});
                i = j;
            }
            else if (std::isdigit(c))
            {
                size_t j = i + 1;
                while (j < top.size() && (std::isalnum((unsigned char)top[j]) || top[j] == '_' || top[j] == '.')) ++j;
                toks.push_back({"0", false});
                i = j;
            }
            else
            {
                toks.push_back({std::string(1, (char)c), false});
                ++i;
            }
        }
        auto isP = [&](size_t k, char ch) { return k < toks.size() && !toks[k].ident && toks[k].text.size() == 1 && toks[k].text[0] == ch; };
        auto isModifier = [&](const Tok& t) { return t.ident && (t.text == "static" || t.text == "const"); };

        for (size_t i = 0; i < toks.size(); ++i)
        {
            // struct Name
            if (toks[i].ident && toks[i].text == "struct" && i + 1 < toks.size() && toks[i + 1].ident)
                add(toks[i + 1].text);

            // type name(   -> a function (a macro header "#define NAME(" is no function)
            if (toks[i].ident && i >= 1 && toks[i - 1].ident && isP(i + 1, '(') && !(i >= 2 && isP(i - 2, '#')))
                add(toks[i].text);

            // [static|const]+ type name  followed by  = [ ;   -> a constant / variable
            if (isModifier(toks[i]) && !(i >= 1 && toks[i - 1].ident && isModifier(toks[i - 1])))
            {
                size_t k = i;
                while (k < toks.size() && isModifier(toks[k])) ++k;
                if (k + 2 < toks.size() && toks[k].ident && toks[k + 1].ident && (isP(k + 2, '=') || isP(k + 2, '[') || isP(k + 2, ';')))
                    add(toks[k + 1].text);
            }
        }

        return names;
    }

    // The effect's source wrapped for its pass, as the k-th effect: its names get the prefix fxK_ and its Effect becomes EffectK.
    // Fetch(uv) inside it is the pass's INPUT picture (the result of everything in front of the pass); no wrapper changes it, no effect ever re-runs another one.
    std::string Wrap(const std::string& src, int k)
    {
        const std::string prefix = "fx" + std::to_string(k) + "_";
        const std::vector<std::string> names = FileLevelNames(src);

        std::string out;
        out += "#define Effect Effect" + std::to_string(k) + "\n";
        for (const std::string& n : names)
            out += "#define " + n + " " + prefix + n + "\n";
        out += "#line 1\n";
        out += src;
        out += "\n";
        for (const std::string& n : names)
            out += "#undef " + n + "\n";
        out += "#undef Effect\n";
        return out;
    }

    // The lines that fill the EffectInput `e` for the j-th effect of a chain (everything but e.uv / e.time / e.aspect, set once by the caller): its colour so far, its parameters and its mask
    std::string FillInput(int j)
    {
        std::string out = "    e.color = o;\n";
        static const char* const kValueNames[4] = { "values", "values2", "values3", "values4" };
        for (int v = 0; v < 4; ++v)
            out += std::string("    e.") + kValueNames[v] + " = g_FxP[" + std::to_string(j * 4 + v) + "];\n";
        static const char* const kMaskNames[4] = { "mask0", "mask1", "mask2", "mask3" };
        for (int v = 0; v < 4; ++v)
            out += std::string("    e.") + kMaskNames[v] + " = g_FxM[" + std::to_string(j * 4 + v) + "];\n";
        out += "    e.extBase = " + std::to_string(j * kFxExtVec4) + ";\n";
        return out;
    }

    // Stage 4: the shader head of a pass of the multi pass renderer = the usual head with Fetch renamed SparkyFetchTex, then the picture space Fetch (kPSEffectMpFetch), then the effect declaration.
    // SPARKY_MULTIPASS is defined first: the C# pad wrapper (EffectLibrary.WithStrength) tests it. (The transition is its own pass: Pipelines/TransitionPipeline.cpp.)
    // Stage 01 (SparkyStd): the standard library goes in once, right after the declarations and before the effects (SparkyStdText(), Shaders/SparkyStdUse.h; SPARKYEDIT_FX_STD=off leaves it out).
    // linear: some effect of the pass carries `sparky:linear`, so Fetch() hands out the pass textures unclamped (SPARKY_HDR_FETCH, see kPSTransitionHead).
    // backdrop (Stage 07): some effect of the pass carries `sparky:backdrop`: HasBackdrop / FetchBackdrop / FetchBackdropBlur / PictureToCanvas go in after the aux block.
    // aux (Stage 05): some effect of the pass carries `sparky:depth` / `sparky:matte`: FetchDepth, FetchMatte, DepthNormal, HasDepth, HasMatte go in last (they call Fetch, so after the picture space Fetch).
    // textures: some effect of the pass uses an image set (SPARKY_TEX_): the texture helpers (SpLut, SpBlueNoise ...) go in after the library (Stage 04). FxTexLod ... are inside kPSEffectDecl already.
    std::string MultipassPreamble(bool linear = false, bool textures = false, bool aux = false, bool backdrop = false)
    {
        std::string head = kPSTransitionHead;
        const size_t p   = head.find(kPSMpFetchName);
        if (p != std::string::npos)
            head.replace(p, std::char_traits<char>::length(kPSMpFetchName), kPSMpFetchNewName);
        return std::string("#define SPARKY_MULTIPASS 1\n") + SparkyHdrDefine(linear) + head + "\n" + kPSEffectMpFetch + "\n" + kPSEffectDecl + "\n" + SparkyStdText() + (textures ? SparkyStdTexText() : std::string()) + (aux ? SparkyAuxText() : std::string()) + (backdrop ? SparkyBackdropText() : std::string());
    }

    // The head of a one pass shader (a layer without room): the same text in the same order as MultipassPreamble, without the picture space Fetch. ONE place for the solo build (blame) and the chain build.
    std::string PlainPreamble(bool linear = false, bool textures = false, bool aux = false, bool backdrop = false)
    {
        return std::string(SparkyHdrDefine(linear)) + kPSTransitionHead + "\n" + kPSEffectDecl + "\n" + SparkyStdText() + (textures ? SparkyStdTexText() : std::string()) + (aux ? SparkyAuxText() : std::string()) + (backdrop ? SparkyBackdropText() : std::string());
    }

    // The cache key of ONE pass pipeline: the effects of the pass in order, then its variant.
    // depth: the pass of a picture of the 3D scene (depth tested pipeline): the same shader, another depth state. offscreen: the pass draws into a texture.
    // pictureSpace: the pass works in padded picture space (kPSEffectMpFetch); false = the plain one pass shader of a layer without room (see GetOnePassPso).
    std::string Key(const std::vector<int>& effects, bool depth = false, bool offscreen = false, bool pictureSpace = false)
    {
        std::string k;
        for (size_t i = 0; i < effects.size(); ++i)
            k += (i ? "," : "") + std::to_string(effects[i]);
        if (depth)
            k += "|depth";
        if (offscreen)
            k += "|offscreen";
        if (pictureSpace)
            k += "|mp";
        return k;
    }
} // namespace

// The same pipeline as the plain layer (LayerPipeline.cpp), with the given pixel shader. depth = the variant of a picture of the 3D scene (PsoDepth): depth tested against the
// meshes and written like them. offscreen = the variant that draws into an RGBA16F texture (a pass into a texture): single sample, no depth, no scissor, no blending (the shader returns premultiplied colour).
// On failure: a null pointer and `error` = the compiler's messages.
RefCntAutoPtr<IPipelineState> SRRenderer::BuildLayerPso(const std::string& pixelSource, const char* name, std::string& error, bool depth, bool offscreen, bool async, TEXTURE_FORMAT offscreenFormat)
{
    error.clear();
    if (!Device || !Swap)
    {
        error = "the renderer is not ready";
        return {};
    }

    GraphicsPipelineStateCreateInfo ci;
    ci.PSODesc.Name         = name;
    ci.PSODesc.PipelineType = PIPELINE_TYPE_GRAPHICS;

    const SwapChainDesc& sc                     = Swap->GetDesc();
    ci.GraphicsPipeline.NumRenderTargets        = 1;
    ci.GraphicsPipeline.RTVFormats[0]           = sc.ColorBufferFormat;
    ci.GraphicsPipeline.DSVFormat               = TEX_FORMAT_D32_FLOAT;
    ci.GraphicsPipeline.SmplDesc.Count          = (Uint8)SampleCount;
    ci.GraphicsPipeline.PrimitiveTopology       = PRIMITIVE_TOPOLOGY_TRIANGLE_LIST;
    ci.GraphicsPipeline.RasterizerDesc.CullMode = CULL_MODE_NONE;
    ci.GraphicsPipeline.RasterizerDesc.ScissorEnable = True;
    ci.GraphicsPipeline.DepthStencilDesc.DepthEnable = False;
    if (async)
        ci.Flags |= PSO_CREATE_FLAG_ASYNCHRONOUS; // Stage 8: CreateGraphicsPipelineState returns at once, the pipeline is COMPILING until GetStatus says READY
    if (offscreen)
    {
        ci.GraphicsPipeline.RTVFormats[0]                = offscreenFormat;
        ci.GraphicsPipeline.DSVFormat                    = TEX_FORMAT_UNKNOWN;
        ci.GraphicsPipeline.SmplDesc.Count               = 1;
        ci.GraphicsPipeline.RasterizerDesc.ScissorEnable = False;
    }
    if (depth)
    {
        // exactly what LayerPipeline.cpp does for PsoDepth
        ci.GraphicsPipeline.DepthStencilDesc.DepthEnable      = True;
        ci.GraphicsPipeline.DepthStencilDesc.DepthWriteEnable = True;
        ci.GraphicsPipeline.DepthStencilDesc.DepthFunc        = COMPARISON_FUNC_LESS;
    }

    RenderTargetBlendDesc& bd = ci.GraphicsPipeline.BlendDesc.RenderTargets[0];
    bd.BlendEnable    = True;
    bd.SrcBlend       = BLEND_FACTOR_SRC_ALPHA;
    bd.DestBlend      = BLEND_FACTOR_INV_SRC_ALPHA;
    bd.BlendOp        = BLEND_OPERATION_ADD;
    bd.SrcBlendAlpha  = BLEND_FACTOR_ONE;
    bd.DestBlendAlpha = BLEND_FACTOR_INV_SRC_ALPHA;
    bd.BlendOpAlpha   = BLEND_OPERATION_ADD;
    if (offscreen)
        bd.BlendEnable = False; // every pixel of the texture is overwritten (premultiplied colour, alpha included)

    ShaderCreateInfo sci;
    sci.SourceLanguage = SHADER_SOURCE_LANGUAGE_HLSL;
    sci.CompileFlags   = SHADER_COMPILE_FLAG_PACK_MATRIX_ROW_MAJOR;
    if (async)
        sci.CompileFlags |= SHADER_COMPILE_FLAG_ASYNCHRONOUS; // Stage 8: the shader compiles on a worker thread (an error then shows as FAILED status, not in psOut)

    RefCntAutoPtr<IDataBlob> vsOut, psOut;
    RefCntAutoPtr<IShader>   vs, ps;

    sci.Desc.ShaderType = SHADER_TYPE_VERTEX;
    sci.EntryPoint      = "main";
    sci.Desc.Name       = "Sparky effect VS";
    sci.Source          = kVS;
    SparkyCreateShader(Device, sci, &vs, &vsOut);

    sci.Desc.ShaderType = SHADER_TYPE_PIXEL;
    sci.Desc.Name       = "Sparky effect PS";
    sci.Source          = pixelSource.c_str();
    SparkyCreateShader(Device, sci, &ps, &psOut);

    if (!vs || !ps)
    {
        error = "the shader did not compile";
        if (psOut && psOut->GetSize() > 0)
            error += ":\n" + std::string(psOut->GetConstDataPtr<char>(), psOut->GetSize()); // the blob is not guaranteed to be null terminated
        return {};
    }

    ci.pVS = vs;
    ci.pPS = ps;

    ci.PSODesc.ResourceLayout.DefaultVariableType = SHADER_RESOURCE_VARIABLE_TYPE_MUTABLE;
    SamplerDesc linearClamp;
    linearClamp.MinFilter     = FILTER_TYPE_ANISOTROPIC;
    linearClamp.MagFilter     = FILTER_TYPE_ANISOTROPIC;
    linearClamp.MipFilter     = FILTER_TYPE_ANISOTROPIC;
    linearClamp.AddressU      = TEXTURE_ADDRESS_CLAMP;
    linearClamp.AddressV      = TEXTURE_ADDRESS_CLAMP;
    linearClamp.AddressW      = TEXTURE_ADDRESS_CLAMP;
    linearClamp.MaxAnisotropy = 16;
    ImmutableSamplerDesc samplers[] = {{SHADER_TYPE_PIXEL, "g_Sampler", linearClamp}};
    ci.PSODesc.ResourceLayout.ImmutableSamplers    = samplers;
    ci.PSODesc.ResourceLayout.NumImmutableSamplers = 1;
    FxApplyLayout(ci.PSODesc.ResourceLayout); // g_FxTex0..7: the effect image sets, dynamic (Frame/EffectTextures.cpp)

    RefCntAutoPtr<IPipelineState> pso;
    Device->CreateGraphicsPipelineState(ci, &pso);
    if (!pso)
        error = "the pipeline could not be created";
    return pso;
}

// The pipeline of ONE pass: the effects of the pass in order (a head that samples its input first, then the pointwise effects fused behind it), as one pixel shader. Effects that failed before (or fail now)
// are left out; `kept` is the bit mask (a bit per effect, FxMask) of the positions of `effects` that made it in. Null when none is left (the caller draws the layer without that pass).
// depth = for a picture of the 3D scene (depth tested pipeline). offscreen = the pass draws into an RGBA16F texture. pictureSpace = padded picture space (see kPSEffectMpFetch).
// Callers use GetPassPso (a pass of a plan with two or more passes) or GetOnePassPso (a plan with ONE pass); nothing else builds effect shaders.
static_assert(kMaxFx * 4 == 512, "the cbuffers of Shaders/LayerShaders.h declare g_FxP[512] and g_FxM[512]: change them together with kMaxFx");
static_assert(kMaskFloats == 16, "an effect's mask header is four float4, read as g_FxM[4 * effect + j]");
static_assert(kMaskPoolPoints / 2 == 512, "the cbuffers of Shaders/LayerShaders.h declare g_FxPts[512] (two vertices per float4): change them together with kMaskPoolPoints");

IPipelineState* SRRenderer::GetFusedPso(const int* effects, int count, FxMask* kept, bool depth, bool offscreen, bool pictureSpace)
{
    if (kept)
        kept->reset();
    if (!effects || count <= 0)
        return nullptr;
    count = count < kMaxFx ? count : kMaxFx;
    // The usable effects of the request, with their position in it
    std::vector<int> ids;
    FxMask           mask;
    for (int i = 0; i < count; ++i)
    {
        auto it = ShaderEffects.find(effects[i]);
        if (it == ShaderEffects.end() || it->second.Failed)
            continue;
        ids.push_back(effects[i]);
        mask.set((size_t)i);
    }
    if (ids.empty())
        return nullptr;

    const std::string key = Key(ids, depth, offscreen, pictureSpace);
    const bool        mpSpace = pictureSpace; // padded picture space, see kPSEffectMpFetch

    // Something in the chain is wrong (the compiler said so right now, or an asynchronous build came back FAILED): find out which effect, mark it failed (with its own messages) and build the chain of the
    // others. The one effect builds are SYNCHRONOUS on purpose: only then the compiler's messages come back (SR_GetEffectError shows them). A one time hitch for a broken effect, never for a good one.
    auto blame = [&](const std::string& error) -> IPipelineState* {
        OutputDebugStringA(("SceneRenderer: effect chain " + key + ": " + error + "\n").c_str());
        bool culprit = false;
        for (int id : ids)
        {
            const bool  soloLinear = SparkySourceIsLinear(ShaderEffects[id].Source);
            const bool  soloTex    = SparkySourceUsesTextures(ShaderEffects[id].Source);
            const bool  soloAux    = SparkySourceUsesAux(ShaderEffects[id].Source);
            const bool  soloBd     = SparkySourceUsesBackdrop(ShaderEffects[id].Source);
            std::string solo = (mpSpace ? MultipassPreamble(soloLinear, soloTex, soloAux, soloBd) : PlainPreamble(soloLinear, soloTex, soloAux, soloBd)) + Wrap(ShaderEffects[id].Source, 0) + kPSEffectMainBegin + (mpSpace ? kPSEffectStartMultipass : kPSEffectStartPlain) + (soloBd ? SparkyBackdropInitCall(mpSpace) : "") +
                               "    EffectInput e;\n    e.uv = " + (mpSpace ? "sparkyUv" : "i.UV") + ";\n    e.time = g_FxIn.x;\n    e.aspect = g_FxIn.y;\n    e.color = o;\n    e.values = g_FxP[0];\n    e.values2 = g_FxP[1];\n    e.values3 = g_FxP[2];\n    e.values4 = g_FxP[3];\n    e.mask0 = g_FxM[0];\n    e.mask1 = g_FxM[1];\n    e.mask2 = g_FxM[2];\n    e.mask3 = g_FxM[3];\n    e.extBase = 0;\n    o = Effect0(e);\n" + kPSEffectMainEnd;
            std::string soloError;
            if (!BuildLayerPso(solo, "Sparky effect PSO", soloError))
            {
                ShaderEffect& fx = ShaderEffects[id];
                fx.Failed        = true;
                fx.Error         = soloError;
                culprit          = true;
            }
        }

        if (!culprit)
        {
            // every effect builds alone, but not together (two effects colliding): blame the chain on all of them, so nothing is silent
            for (int id : ids)
            {
                ShaderEffect& fx = ShaderEffects[id];
                fx.Failed        = true;
                fx.Error         = "it does not compile together with the other effects of its pass:\n" + error;
            }
            return nullptr;
        }

        EffectChains[key].Kept.reset();
        return GetFusedPso(effects, count, kept, depth, offscreen, pictureSpace); // without the effects that failed
    };

    auto hit = EffectChains.find(key);
    if (hit != EffectChains.end())
    {
        EffectChain& ch = hit->second;
        if (!ch.Pso)
            return nullptr; // tried and failed: its effects are marked failed, the next request filters them out
        if (ch.Pending)
        {
            // Stage 8: built asynchronously. Still compiling: the caller skips these effects for this frame (null), the frame never waits. The export (FinalQuality) waits: a final frame has all its effects.
            const PIPELINE_STATE_STATUS st = ch.Pso->GetStatus(FinalQuality);
            if (st != PIPELINE_STATE_STATUS_READY && st != PIPELINE_STATE_STATUS_FAILED)
            {
                ++PsoWaitCount;
                return nullptr;
            }
            const bool failed = st == PIPELINE_STATE_STATUS_FAILED;
            if (ch.StartMs >= 0.0) // (PumpPipelines marks a failure it already reported with StartMs < 0)
            {
                ++PsoReadyEvents;
                NotePsoBuilt(key, NowMs() - ch.StartMs, FinalQuality ? "waited" : "async", !failed, ch.Warm);
            }
            ch.Pending = false;
            if (failed)
            {
                ch.Pso.Release();
                return blame("the pipeline did not build (the compiler's messages are in the debug output; the effects of it are checked one by one now)");
            }
        }
        if (kept)
            *kept = mask;
        return ch.Pso.RawPtr();
    }

    // Build: head + effect declaration + every effect wrapped + a generated main
    // Stage 8: the viewer's renderer builds it on worker threads (AsyncPsoNow): the layer is drawn without these effects until it is READY
    const bool  async = AsyncPsoNow();
    bool        chainLinear = false; // any effect of the pass with `sparky:linear`
    bool        chainTex    = false; // any effect of the pass that uses an image set (Stage 04: then the texture helpers are added)
    bool        chainBd     = false; // any effect of the pass with `sparky:backdrop` (Stage 07: then kPSBackdropDecl is added)
    bool        chainAux    = false; // any effect of the pass with `sparky:depth` / `sparky:matte` (Stage 05: then kPSAuxDecl is added)
    for (int id : ids)
    {
        chainLinear = chainLinear || SparkySourceIsLinear(ShaderEffects[id].Source);
        chainTex    = chainTex || SparkySourceUsesTextures(ShaderEffects[id].Source);
        chainAux    = chainAux || SparkySourceUsesAux(ShaderEffects[id].Source);
        chainBd     = chainBd || SparkySourceUsesBackdrop(ShaderEffects[id].Source);
    }
    std::string src = mpSpace ? MultipassPreamble(chainLinear, chainTex, chainAux, chainBd) : PlainPreamble(chainLinear, chainTex, chainAux, chainBd);
    for (size_t k = 0; k < ids.size(); ++k)
        src += Wrap(ShaderEffects[ids[k]].Source, (int)k);

    src += kPSEffectMainBegin;
    src += mpSpace ? kPSEffectStartMultipass : kPSEffectStartPlain;
    if (chainBd)
        src += SparkyBackdropInitCall(mpSpace);
    src += std::string("    EffectInput e;\n    e.uv = ") + (mpSpace ? "sparkyUv" : "i.UV") + ";\n    e.time = g_FxIn.x;\n    e.aspect = g_FxIn.y;\n";
    for (size_t k = 0; k < ids.size(); ++k)
    {
        src += FillInput((int)k);
        src += "    o = Effect" + std::to_string(k) + "(e);\n";
    }
    src += offscreen ? kPSEffectMainEndPremul : kPSEffectMainEnd;

    std::string  error;
    EffectChain& chain = EffectChains[key];
    const double t0    = NowMs();
    chain.Pso          = BuildLayerPso(src, offscreen ? "Sparky effect pass PSO (offscreen)" : depth ? "Sparky effect pass PSO (depth)" : "Sparky effect pass PSO", error, depth, offscreen, async);
    chain.Pending      = false;
    chain.StartMs      = t0;
    chain.Warm         = WarmBuilding;
    if (chain.Pso)
    {
        chain.Kept = mask;
        if (async)
        {
            const PIPELINE_STATE_STATUS st = chain.Pso->GetStatus(false);
            if (st == PIPELINE_STATE_STATUS_FAILED)
            {
                NotePsoBuilt(key, NowMs() - t0, "async", false, chain.Warm);
                chain.Pso.Release();
                return blame("the pipeline did not build (the compiler's messages are in the debug output; the effects of it are checked one by one now)");
            }
            if (st != PIPELINE_STATE_STATUS_READY)
            {
                chain.Pending = true; // compiling on the worker threads: PumpPipelines (every frame) and the next request for this key find out when it is done
                PsoPendingKeys.push_back(key);
                ++PsoWaitCount;
                return nullptr;
            }
        }
        NotePsoBuilt(key, NowMs() - t0, async ? "async" : "sync", true, chain.Warm);
        if (kept)
            *kept = mask;
        return chain.Pso.RawPtr();
    }

    return blame(error);
}

// Stage 8: true when a pipeline may be built asynchronously right now: the multi pass renderer is on, the host opted in (the viewer's renderer; thumbnails and anything else compile synchronously as ever),
// it is not the final render (export), SPARKYEDIT_FX_ASYNC is not 0, and the device can do it.
bool SRRenderer::AsyncPsoNow()
{
    if (!AsyncPipelinesWanted || FinalQuality || !Device)
        return false;
    if (AsyncFxEnv < 0)
    {
        AsyncFxEnv = GetEnvInt("SPARKYEDIT_FX_ASYNC", 1) != 0 ? 1 : 0;
        if (AsyncFxEnv == 0)
            OutputDebugStringA("SceneRenderer: SPARKYEDIT_FX_ASYNC=0 (effect pipelines compile on the render thread, stage 8)\n");
    }
    if (AsyncFxEnv == 0)
        return false;
    if (AsyncCaps < 0)
    {
        AsyncCaps = (GetEnvInt("SPARKYEDIT_FX_ASYNC_DEVICE", 0) != 0 && Device->GetDeviceInfo().Features.AsyncShaderCompilation == DEVICE_FEATURE_STATE_ENABLED) ? 1 : 0; // opt-in whatever the device reports: this Diligent build reported ENABLED although it was asked for DISABLED
        OutputDebugStringA(AsyncCaps == 1 ? "SceneRenderer: effect pipelines compile asynchronously (stage 8)\n" : "SceneRenderer: effect pipelines compile on the render thread (stage 8; the device was created without async shader compilation, set SPARKYEDIT_FX_ASYNC_DEVICE=1 to opt in)\n");
    }
    return AsyncCaps == 1;
}

// Stage 8: one line of the compile report (SR_GetEffectCompileReport):
//   "C key=<effect,effect|variant> ms=<n.n> how=<sync|async|waited> warm=<0|1> ok=<0|1>"
// ms = request to READY (async: seen by the next frame, so up to a frame late); sync = what the render thread waited. The effect ids are the host's ShaderIndex.
void SRRenderer::NotePsoBuilt(const std::string& key, double ms, const char* how, bool ok, bool warm)
{
    char line[400];
    std::snprintf(line, sizeof(line), "C key=%s ms=%.1f how=%s warm=%d ok=%d", key.c_str(), ms, how, warm ? 1 : 0, ok ? 1 : 0);
    if (PsoEvents.size() < 256) // the host drains it every second; never grows without bound
        PsoEvents.emplace_back(line);
    OutputDebugStringA((std::string("SceneRenderer: pipeline ") + line + "\n").c_str());
}

// Stage 8: once per frame (Frame/RenderCanvas.cpp, before the passes). (1) Finds the asynchronous pipelines that finished, logs them and counts them for the host (a paused viewer draws again: SR_PollPipelines).
// (2) Feeds the warm up: the pipelines of every registered effect alone are built in the background, a couple at a time, so the first use of an effect finds it ready.
void SRRenderer::PumpPipelines()
{
    CheckPendingPipelines();
    FeedWarmup();
}

// The finished-check of PumpPipelines on its own: needs no frame, so the host can call it (SR_PollPipelines) while the viewer is PAUSED. Without it a paused viewer never learns that a background
// pipeline finished (the check used to run only inside a rendered frame, and a paused viewer renders none): the frame drawn without the new effects stayed on screen until something else redrew it.
void SRRenderer::CheckPendingPipelines()
{
    for (size_t i = 0; i < PsoPendingKeys.size();)
    {
        auto it = EffectChains.find(PsoPendingKeys[i]);
        if (it == EffectChains.end() || !it->second.Pending || !it->second.Pso)
        {
            PsoPendingKeys.erase(PsoPendingKeys.begin() + (std::ptrdiff_t)i); // resolved by a request, or dropped with its effect (re-registered)
            continue;
        }
        EffectChain&                ch = it->second;
        const PIPELINE_STATE_STATUS st = ch.Pso->GetStatus(false);
        if (st != PIPELINE_STATE_STATUS_READY && st != PIPELINE_STATE_STATUS_FAILED)
        {
            ++i;
            continue;
        }
        ++PsoReadyEvents;
        if (st == PIPELINE_STATE_STATUS_READY)
        {
            ch.Pending = false;
            NotePsoBuilt(it->first, NowMs() - ch.StartMs, "async", true, ch.Warm);
        }
        else
        {
            NotePsoBuilt(it->first, NowMs() - ch.StartMs, "async", false, ch.Warm);
            ch.StartMs = -1.0; // reported; it stays Pending so the next request for it runs the culprit search (GetFusedPso)
        }
        PsoPendingKeys.erase(PsoPendingKeys.begin() + (std::ptrdiff_t)i);
    }
}

// The start up warm up: builds the pipelines of the registered effects in the background, a couple per frame
void SRRenderer::FeedWarmup()
{
    if (FxWarmQueue.empty() || !AsyncPsoNow())
        return;
    if (WarmupEnv < 0)
    {
        WarmupEnv = GetEnvInt("SPARKYEDIT_FX_WARMUP", 1) != 0 ? 1 : 0;
        if (WarmupEnv == 0)
            OutputDebugStringA("SceneRenderer: SPARKYEDIT_FX_WARMUP=0 (no background pipeline warm up, stage 8)\n");
    }
    if (WarmupEnv == 0)
    {
        FxWarmQueue.clear();
        return;
    }
    int started = 0;
    while (!FxWarmQueue.empty() && started < 2 && PsoPendingKeys.size() < 4)
    {
        const int item    = FxWarmQueue.back();
        FxWarmQueue.pop_back();
        const int id      = item / 4;
        const int variant = item % 4;
        auto      it      = ShaderEffects.find(id);
        if (it == ShaderEffects.end() || it->second.Failed || it->second.GpuGaussian) // a Gaussian Blur is a host node, not a shader
            continue;
        const int one[1] = {id};
        FxMask    k;
        WarmBuilding = true;
        if (variant == 2)
            GetOnePassPso(one, 1, &k, false); // the one pass pipeline of this one effect (a one effect layer is drawn with it)
        else
            GetPassPso(one, 1, variant, &k);                  // 0 = a pass that draws into a texture, 1 = the pass that draws onto the canvas
        WarmBuilding = false;
        ++started;
    }
}

// The pipeline of one pass of a plan with two or more passes. See the declaration in Internal/RendererContext.h. Per pass keys, so a pass that two chains share is built once.
// variant: 0 = the pass draws into a texture, 1 = the pass draws onto the canvas, 2 = the pass draws onto the canvas depth tested (a picture of the 3D scene).
IPipelineState* SRRenderer::GetPassPso(const int* ids, int count, int variant, FxMask* kept)
{
    return GetFusedPso(ids, count, kept, variant == 2, variant == 0, true);
}

// The pipeline of a plan with ONE pass (a head and the pointwise effects behind it, or only pointwise effects) on a layer without room around the picture: drawn straight onto the canvas, in the layer's
// own uv (no padded picture space). It IS the single pass of the plan, not a second renderer.
IPipelineState* SRRenderer::GetOnePassPso(const int* ids, int count, FxMask* kept, bool depth)
{
    return GetFusedPso(ids, count, kept, depth, false, false);
}

// ================= Stage 06: the pipelines of the sub-passes of a multi pass effect =================
// One pipeline per sub-pass: the multi pass head (picture space Fetch, HDR Fetch always on) + the declarations + the Sparky library + kPSMultiPassDecl + the file (wrapped like any effect: its names get the prefix fx0_)
// + a generated main that calls the pass's entry. A pass before the last writes premultiplied colour into a texture of its own (RGBA16F, or R11G11B10F); the LAST pass mixes the effect's strength and mask in
// (original = what it reads as its input) and always writes RGBA16F. Cache key "mp:<effect>#<pass>" in EffectChains (the async build, PumpPipelines and the report treat it like any other chain).
// Returns null when the pipeline is still compiling (*building = true: the node is skipped this frame) or failed (the EFFECT is marked failed, the error names the pass).
bool SRRenderer::MultiPassEffectsEnabled()
{
    static const bool on = []() {
        char        buf[16] = {};
        const DWORD n       = GetEnvironmentVariableA("SPARKYEDIT_FX_MULTIPASS_EFFECTS", buf, (DWORD)sizeof(buf));
        if (n == 0 || n >= sizeof(buf))
            return true;
        return !(_stricmp(buf, "off") == 0 || _stricmp(buf, "0") == 0 || _stricmp(buf, "false") == 0);
    }();
    return on;
}

IPipelineState* SRRenderer::GetSubPassPso(int effect, int pass, bool* building)
{
    if (building)
        *building = false;
    auto it = ShaderEffects.find(effect);
    if (it == ShaderEffects.end() || it->second.Failed || !it->second.MultiPass || pass < 0 || pass >= (int)it->second.Passes.size())
        return nullptr;
    ShaderEffect&     fx   = it->second;
    const SubPass     sp   = fx.Passes[(size_t)pass]; // a copy: fail() below may clear the table
    const bool        last = pass + 1 == (int)fx.Passes.size();
    const std::string key  = "mp:" + std::to_string(effect) + "#" + std::to_string(pass);

    auto fail = [&](const std::string& error) -> IPipelineState* {
        OutputDebugStringA(("SceneRenderer: multi pass effect " + key + ": " + error + "\n").c_str());
        fx.Failed = true;
        fx.Error  = "pass " + std::to_string(pass) + " '" + sp.Name + "' (entry " + sp.Entry + ") does not compile:\n" + error;
        EffectChain& ch = EffectChains[key];
        ch.Pso.Release();
        ch.Pending = false;
        return nullptr;
    };

    auto hit = EffectChains.find(key);
    if (hit != EffectChains.end())
    {
        EffectChain& ch = hit->second;
        if (!ch.Pso)
            return nullptr;
        if (ch.Pending)
        {
            const PIPELINE_STATE_STATUS st = ch.Pso->GetStatus(FinalQuality);
            if (st != PIPELINE_STATE_STATUS_READY && st != PIPELINE_STATE_STATUS_FAILED)
            {
                ++PsoWaitCount;
                if (building)
                    *building = true;
                return nullptr;
            }
            ch.Pending = false;
            if (st == PIPELINE_STATE_STATUS_FAILED)
            {
                ch.Pso.Release();
                return fail("the pipeline did not build (the compiler's messages are in the debug output)");
            }
            if (ch.StartMs >= 0.0)
            {
                ++PsoReadyEvents;
                NotePsoBuilt(key, NowMs() - ch.StartMs, FinalQuality ? "waited" : "async", true, false);
            }
        }
        return ch.Pso.RawPtr();
    }

    const bool linear = true; // the pass textures are RGBA16F / R11G11B10F: values above 1.0 must survive from pass to pass
    const bool tex    = SparkySourceUsesTextures(fx.Source);
    const bool aux    = SparkySourceUsesAux(fx.Source);
    const bool bd     = SparkySourceUsesBackdrop(fx.Source); // Stage 07: compiles; a node's sub-passes draw into textures, so HasBackdrop() is 0 there
    std::string  head = kPSTransitionHead;
    const size_t p    = head.find(kPSMpFetchName);
    if (p != std::string::npos)
        head.replace(p, std::char_traits<char>::length(kPSMpFetchName), kPSMpFetchNewName);
    std::string src = std::string("#define SPARKY_MULTIPASS 1\n") + SparkyHdrDefine(linear) + head + "\n" + kPSEffectMpFetch + "\n" + kPSEffectDecl + "\n" + SparkyStdText() + (tex ? SparkyStdTexText() : std::string()) + (aux ? SparkyAuxText() : std::string()) + (bd ? SparkyBackdropText() : std::string());
    for (size_t i = 0; i < fx.Passes.size(); ++i)
        src += "#define SPARKY_PASS_" + SparkyPassMacroName(fx.Passes[i].Name) + " " + std::to_string(i) + "\n";
    for (int k = 0; k < 3; ++k)
        src += "#define SPARKY_EXTRA" + std::to_string(k) + " " + std::to_string(k < sp.ExtraCount ? sp.Extra[k] : -2) + "\n";
    src += kPSMultiPassDecl;
    src += Wrap(fx.Source, 0);
    src += kPSEffectMainBegin;
    src += kPSEffectStartMultipass;
    src += "    EffectInput e;\n    e.uv = sparkyUv;\n    e.time = g_FxIn.x;\n    e.aspect = g_FxIn.y;\n";
    src += FillInput(0);
    if (last)
    {
        src += "    float  sparkyStrength = saturate(e.values4.w) * SparkyMaskCoverage(e);\n    float4 sparkyOriginal = e.color;\n    e.values4.w = 0.0;\n";
        src += "    float4 sparkyResult = fx0_" + sp.Entry + "(e);\n    o = lerp(sparkyOriginal, sparkyResult, sparkyStrength);\n";
    }
    else
        src += "    o = fx0_" + sp.Entry + "(e);\n";
    src += kPSEffectMainEndPremul;

    const bool   async = AsyncPsoNow();
    std::string  error;
    EffectChain& chain = EffectChains[key];
    const double t0    = NowMs();
    chain.Pso          = BuildLayerPso(src, "Sparky multi pass effect PSO", error, false, true, async, sp.Format == 1 && !last ? TEX_FORMAT_R11G11B10_FLOAT : TEX_FORMAT_RGBA16_FLOAT);
    chain.Pending      = false;
    chain.StartMs      = t0;
    chain.Warm         = false;
    if (!chain.Pso)
        return fail(error);
    if (async)
    {
        const PIPELINE_STATE_STATUS st = chain.Pso->GetStatus(false);
        if (st == PIPELINE_STATE_STATUS_FAILED)
        {
            NotePsoBuilt(key, NowMs() - t0, "async", false, false);
            chain.Pso.Release();
            return fail("the pipeline did not build (the compiler's messages are in the debug output)");
        }
        if (st != PIPELINE_STATE_STATUS_READY)
        {
            chain.Pending = true;
            PsoPendingKeys.push_back(key);
            ++PsoWaitCount;
            if (building)
                *building = true;
            return nullptr;
        }
    }
    NotePsoBuilt(key, NowMs() - t0, async ? "async" : "sync", true, false);
    return chain.Pso.RawPtr();
}
