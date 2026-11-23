// Frame/ChainPlanner.cpp: see ChainPlanner.h. Pure CPU, standard library only.
#include "Frame/ChainPlanner.h"

#include <cstdlib>

#include <algorithm>
#include <cctype>
#include <cstdio>

namespace
{
    bool IsIdent(char c)
    {
        return std::isalnum((unsigned char)c) != 0 || c == '_';
    }

    // Does `word` occur in `s` as a whole identifier (not part of a longer name) starting at `from`? Returns its position or npos.
    size_t FindWord(const std::string& s, const char* word, size_t from)
    {
        const size_t n = std::char_traits<char>::length(word);
        for (size_t p = s.find(word, from); p != std::string::npos; p = s.find(word, p + 1))
        {
            const bool leftOk  = p == 0 || !IsIdent(s[p - 1]);
            const bool rightOk = p + n >= s.size() || !IsIdent(s[p + n]);
            if (leftOk && rightOk)
                return p;
        }
        return std::string::npos;
    }

    // "e.time" as a whole expression: e, optional blanks, '.', optional blanks, time
    bool UsesEDotTime(const std::string& code)
    {
        for (size_t p = FindWord(code, "e", 0); p != std::string::npos; p = FindWord(code, "e", p + 1))
        {
            size_t q = p + 1;
            while (q < code.size() && std::isspace((unsigned char)code[q]))
                ++q;
            if (q >= code.size() || code[q] != '.')
                continue;
            ++q;
            while (q < code.size() && std::isspace((unsigned char)code[q]))
                ++q;
            if (code.compare(q, 4, "time") == 0 && (q + 4 >= code.size() || !IsIdent(code[q + 4])))
                return true;
        }
        return false;
    }
}

std::string StripShaderComments(const std::string& src)
{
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
    return clean;
}

EffectSourceInfo ClassifyEffectSource(const std::string& source)
{
    EffectSourceInfo info;

    // The markers live in comments (see Effects/*.hlsl), so they are looked for in the RAW source, the same way Layers.cpp always did.
    info.UsesPad         = source.find("sparky:pad") != std::string::npos;
    info.IsHostPass      = source.find("sparky:gpu-gaussian") != std::string::npos;
    info.PointwiseMarker = source.find("sparky:pointwise") != std::string::npos;
    const bool hostMoves = source.find("sparky:motion") != std::string::npos || source.find("sparky:automotion") != std::string::npos;

    // Everything else is looked for in the CODE (comments blanked).
    const std::string code = StripShaderComments(source);
    info.Animated          = hostMoves || UsesEDotTime(code);

    // Every real Fetch( call and its argument text
    for (size_t p = FindWord(code, "Fetch", 0); p != std::string::npos; p = FindWord(code, "Fetch", p + 1))
    {
        size_t q = p + 5;
        while (q < code.size() && std::isspace((unsigned char)code[q]))
            ++q;
        if (q >= code.size() || code[q] != '(')
            continue; // the word without a call (never happens in an effect, but harmless)
        int         depth = 0;
        std::string arg;
        size_t      r = q;
        for (; r < code.size(); ++r)
        {
            const char c = code[r];
            if (c == '(')
            {
                if (++depth == 1)
                    continue;
            }
            else if (c == ')')
            {
                if (--depth == 0)
                    break;
            }
            if (!std::isspace((unsigned char)c))
                arg += c;
        }
        ++info.FetchCalls;
        if (arg != "e.uv")
            ++info.FetchOtherArgs;
    }

    info.SamplesInput = info.FetchCalls > 0;
    // Stage 05: FetchMatte(uv) reads the alpha of the effect's INPUT picture at uv (kPSAuxDecl), so an effect that calls it samples its input like one that calls Fetch: it starts its pass.
    // (FetchDepth / DepthNormal read the source's depth picture, not the pass input: they stay pointwise.)
    bool usesFetchMatte = false;
    for (size_t p = FindWord(code, "FetchMatte", 0); p != std::string::npos; p = FindWord(code, "FetchMatte", p + 1))
    {
        usesFetchMatte = true;
        ++info.FetchCalls;
        ++info.FetchOtherArgs;
    }
    if (usesFetchMatte)
        info.SamplesInput = true;
    if (info.PointwiseMarker && !usesFetchMatte)
    {
        if (info.FetchOtherArgs > 0)
            info.Warning = "carries sparky:pointwise but also calls Fetch with an argument other than e.uv (" + std::to_string(info.FetchOtherArgs) + " call(s)): it is treated as a sampling effect";
        else
            info.SamplesInput = false; // only Fetch(e.uv) (the pixel itself): the effect may be fused into a pointwise pass
    }
    return info;
}

std::string FormatEffectClass(int id, const EffectSourceInfo& info)
{
    char b[200];
    std::snprintf(b, sizeof(b), "id=%d samples=%d fetchCalls=%d pad=%d anim=%d host=%d pointwiseMarker=%d", id, info.SamplesInput ? 1 : 0, info.FetchCalls, info.UsesPad ? 1 : 0,
                  info.Animated ? 1 : 0, info.IsHostPass ? 1 : 0, info.PointwiseMarker ? 1 : 0);
    std::string s = b;
    if (!info.Warning.empty())
        s += " WARNING: " + info.Warning;
    return s;
}

PassPlan PlanChain(const PlanInput& in, const FxClassLookup& lookup)
{
    PassPlan plan;
    PlanPass cur;
    bool     open = false; // cur holds at least one effect

    auto close = [&]() {
        if (open)
            plan.Passes.push_back(cur);
        cur  = PlanPass{};
        open = false;
    };

    for (int e = 0; e < in.Count; ++e)
    {
        const FxClass c = lookup(in.FxIds[e]);
        if (!c.Known || c.Failed)
        {
            ++plan.Skipped;
            continue;
        }
        if (c.UsesPad)
        {
            ++plan.PadFx;
        }
        if (c.SubPasses > 0)
        {
            close(); // Stage 06: a multi pass effect is a node of its own: nothing before it is fused into it, nothing after it into its last sub-pass
            cur.FirstFx   = e;
            cur.Count     = 1;
            cur.IsMulti   = true;
            cur.SubPasses = c.SubPasses;
            cur.Fx.push_back(e);
            open = true;
            close();
        }
        else if (c.IsHostPass)
        {
            close();
            cur.FirstFx = e;
            cur.Count   = 1;
            cur.IsHost  = true;
            cur.Fx.push_back(e);
            open = true;
            close();
        }
        else if (c.SamplesInput)
        {
            close(); // a head needs its input as a texture: the pass in front ends here
            cur.FirstFx = e;
            cur.Count   = 1;
            cur.Head    = e;
            cur.Fx.push_back(e);
            open = true;
        }
        else
        {
            if (!open)
                cur.FirstFx = e;
            ++cur.Count;
            cur.Fx.push_back(e);
            open = true;
        }
    }
    close();

    // Stage 7: a layer inside a shader transition runs its effects FIRST and the transition LAST (the transition needs the screen position of its pixels, which a picture sized texture does not have).
    // Every effect pass then writes a texture and the transition is the pass that draws onto the canvas, with Fetch = the texture the effects made. A layer with no usable effect has no plan (it is drawn by the usual transition code).
    if (in.InTransition && !plan.Passes.empty())
    {
        PlanPass trans;
        trans.FirstFx      = in.Count;
        trans.IsTransition = true;
        plan.Passes.push_back(trans);
    }
    // A host pass that ends the chain still has to be drawn onto the canvas: an empty pass copies its texture there.
    // Stage 10: so does the chain of a depth mesh (in.DepthGrid): its effects all run into textures and the grid is drawn with the plain layer shader from the last one.
    else if (!plan.Passes.empty() && (plan.Passes.back().IsHost || plan.Passes.back().IsMulti || in.DepthGrid))
    {
        PlanPass present;
        present.FirstFx   = in.Count;
        present.IsPresent = true;
        plan.Passes.push_back(present);
    }

    return plan;
}

std::string FormatPlan(const PassPlan& plan, const int* fxIds)
{
    std::string s;
    for (size_t p = 0; p < plan.Passes.size(); ++p)
    {
        if (p > 0)
            s += '|';
        const PlanPass& pass = plan.Passes[p];
        if (pass.IsPresent)
        {
            s += '-';
            continue;
        }
        if (pass.IsTransition)
        {
            s += 'T';
            continue;
        }
        if (pass.IsHost)
            s += 'B';
        for (size_t k = 0; k < pass.Fx.size(); ++k)
        {
            if (k > 0)
                s += '+';
            s += std::to_string(fxIds[pass.Fx[k]]);
            if (pass.IsMulti)
                s += "#" + std::to_string(pass.SubPasses);
        }
    }
    return s.empty() ? "none" : s;
}
