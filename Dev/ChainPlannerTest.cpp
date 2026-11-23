// Dev/ChainPlannerTest.cpp: offline test of Native/SceneRenderer/Frame/ChainPlanner.{h,cpp} (no GPU, no renderer).
// Build (from the project root):  g++ -std=c++17 -INative/SceneRenderer -INative/SceneRenderer/Frame Dev/ChainPlannerTest.cpp Native/SceneRenderer/Frame/ChainPlanner.cpp -o chainplannertest
//   MSVC:                         cl /std:c++17 /EHsc /INative\SceneRenderer Dev\ChainPlannerTest.cpp Native\SceneRenderer\Frame\ChainPlanner.cpp
// Run:  chainplannertest Effects        (the folder with the .hlsl files). Prints the classification of every effect and checks the planner on the examples of the plan.
// NOTE: it reads the RAW .hlsl files. The renderer classifies the source AFTER the C# strength / pad wrapper (EffectLibrary.WithStrength), whose pad branch adds a Fetch call:
//       so every sparky:pad effect shows samples=0 or 1 here but is always samples=1 in the renderer.
#include "Frame/ChainPlanner.h"

#include <cstdio>
#include <filesystem>
#include <fstream>
#include <map>
#include <sstream>

namespace fs = std::filesystem;

static int g_fail = 0;
#define CHECK(c)                                                              \
    do                                                                        \
    {                                                                         \
        if (!(c))                                                             \
        {                                                                     \
            std::printf("FAIL line %d: %s\n", __LINE__, #c);                  \
            ++g_fail;                                                         \
        }                                                                     \
    } while (0)

int main(int argc, char** argv)
{
    // ---- 1. the real effect files ----
    std::map<std::string, EffectSourceInfo> byName;
    if (argc > 1)
    {
        for (const auto& f : fs::recursive_directory_iterator(argv[1]))
        {
            if (!f.is_regular_file() || f.path().extension() != ".hlsl")
                continue;
            std::ifstream in(f.path());
            std::stringstream ss;
            ss << in.rdbuf();
            byName[f.path().stem().string()] = ClassifyEffectSource(ss.str());
        }
        int samples = 0, point = 0, host = 0, pad = 0, anim = 0, warn = 0;
        for (const auto& [n, i] : byName)
        {
            std::printf("%-18s samples=%d fetchCalls=%-2d pad=%d anim=%d host=%d %s\n", n.c_str(), i.SamplesInput, i.FetchCalls, i.UsesPad, i.Animated, i.IsHostPass, i.Warning.c_str());
            (i.SamplesInput ? samples : point)++;
            host += i.IsHostPass;
            pad += i.UsesPad;
            anim += i.Animated;
            warn += !i.Warning.empty();
        }
        std::printf("\n%zu effects: %d sample their input, %d are pointwise (of those %d host pass), %d use pad, %d animated, %d warnings\n\n", byName.size(), samples, point, host, pad, anim, warn);
    }

    // ---- 2. classifier unit tests ----
    {
        auto i = ClassifyEffectSource("// Fetch(uv) is the picture\n/* Fetch(x) */ float4 Effect(EffectInput e){ return e.color; }");
        CHECK(!i.SamplesInput && i.FetchCalls == 0);
        i = ClassifyEffectSource("float4 Effect(EffectInput e){ return Fetch(e.uv + 0.01); }");
        CHECK(i.SamplesInput && i.FetchCalls == 1 && i.FetchOtherArgs == 1);
        i = ClassifyEffectSource("// sparky:pointwise\nfloat4 Effect(EffectInput e){ return Fetch( e.uv ); }");
        CHECK(!i.SamplesInput && i.PointwiseMarker && i.Warning.empty());
        i = ClassifyEffectSource("// sparky:pointwise\nfloat4 Effect(EffectInput e){ return Fetch(e.uv) + Fetch(e.uv * 2.0); }");
        CHECK(i.SamplesInput && !i.Warning.empty());
        i = ClassifyEffectSource("float MyFetch(float x){return x;} float4 Effect(EffectInput e){ return e.color * MyFetch(1.0); }");
        CHECK(!i.SamplesInput);
        i = ClassifyEffectSource("float4 Effect(EffectInput e){ float t = e.time; return e.color * t; }");
        CHECK(i.Animated);
        i = ClassifyEffectSource("float4 Effect(EffectInput e){ float t = e.timeline; return e.color; }");
        CHECK(!i.Animated);
        i = ClassifyEffectSource("// sparky:motion\nfloat4 Effect(EffectInput e){ return e.color; }");
        CHECK(i.Animated);
        i = ClassifyEffectSource("// sparky:gpu-gaussian\nfloat4 Effect(EffectInput e){ return e.color; }");
        CHECK(i.IsHostPass && !i.SamplesInput);
        i = ClassifyEffectSource("float4 f(float2 a){ return Fetch(clamp(a, 0.0, 1.0)); }");
        CHECK(i.SamplesInput && i.FetchOtherArgs == 1);
    }

    // ---- 3. planner: the examples of the plan (section 2.1) ----
    // ids: 1 brightness(point) 2 chromakey(head) 3 saturation(point) 4 sharpen(head) 5 glow(head,pad) 6 vignette(point) 7 gaussian(host) 8 broken(failed)
    std::map<int, FxClass> cls;
    auto add = [&](int id, bool samples, bool pad = false, bool host = false, bool failed = false) {
        FxClass c;
        c.Known = true; c.SamplesInput = samples; c.UsesPad = pad; c.IsHostPass = host; c.Failed = failed;
        cls[id] = c;
    };
    add(1, false); add(2, true); add(3, false); add(4, true); add(5, true, true); add(6, false); add(7, false, false, true); add(8, false, false, false, true);
    { FxClass m; m.Known = true; m.SamplesInput = true; m.SubPasses = 5; cls[9] = m; } // 9 = a multi pass effect (5 sub-passes)
    FxClassLookup look = [&](int id) { auto it = cls.find(id); return it == cls.end() ? FxClass{} : it->second; };

    auto plan = [&](std::vector<int> ids, PlanInput base = {}) {
        base.FxIds = ids.data();
        base.Count = (int)ids.size();
        PassPlan p = PlanChain(base, look);
        return std::make_pair(FormatPlan(p, ids.data()), p);
    };

    CHECK(plan({1, 3, 6, 1, 3}).first == "1+3+6+1+3");                // 20 colour effects: one pass
    CHECK(plan({2, 5}).first == "2|5");                                // Chroma Key -> Glow: two passes
    CHECK(plan({1, 2, 3, 4, 5, 6}).first == "1|2+3|4|5+6");           // the 4 pass example of the plan
    CHECK(plan({2, 4, 5, 2, 4}).first == "2|4|5|2|4");                 // every effect samples: one pass each (linear)
    CHECK(plan({2, 8, 3}).first == "2+3");                             // a failed effect is skipped and does not split anything
    CHECK(plan({2, 8, 3}).second.Skipped == 1);
    CHECK(plan({7, 1}).first == "B7|1");                               // blur at the front, colour behind it
    CHECK(plan({1, 7}).first == "1|B7|-");                             // blur at the end needs a present pass
    CHECK(plan({2, 7, 4}).first == "2|B7|4");
    CHECK(plan({7}).first == "B7|-");                                 // Stage 6: a lone blur = the node + a present pass
    CHECK(plan({7, 7}).first == "B7|B7|-");                           // Stage 6: every blur of a chain is a node 
    CHECK(plan({1, 7, 1}).first == "1|B7|1");                         // Stage 6: colour effects on both sides of the blur keep their side
    CHECK(plan({2, 7, 4, 7}).first == "2|B7|4|B7|-");
    CHECK(plan({7}).second.Passes.back().IsPresent && plan({7}).second.TexturePasses() == 1);
    CHECK(plan({7, 8}).first == "B7|-");                              // a failed effect behind the blur is skipped, the blur still ends the chain
    CHECK(plan({}).first == "none");
    CHECK(plan({1, 3}).second.TexturePasses() == 0);
    CHECK(plan({2, 4, 5}).second.TexturePasses() == 2);

    CHECK(plan({2, 5}).second.PadFx == 1);

    // Stage 7: a layer inside a transition: every effect pass writes a texture, the transition ("T") is the pass that draws onto the canvas
    {
        PlanInput t; t.InTransition = true;
        CHECK(plan({1, 3}, t).first == "1+3|T");                       // colour effects only: one texture pass, then the transition
        CHECK(plan({2, 5}, t).first == "2|5|T");                       // Chroma Key -> Glow, then the transition
        CHECK(plan({1, 2, 3, 4, 5, 6}, t).first == "1|2+3|4|5+6|T");
        CHECK(plan({1, 7}, t).first == "1|B7|T");                      // a blur at the end needs no present pass: the transition reads its result
        CHECK(plan({7}, t).first == "B7|T");
        CHECK(plan({7, 1}, t).first == "B7|1|T");
        CHECK(plan({8}, t).first == "none");                           // no usable effect: no plan, the usual transition code draws the layer
        CHECK(plan({}, t).first == "none");
        CHECK(plan({1, 3}, t).second.TexturePasses() == 1 && plan({1, 3}, t).second.Passes.back().IsTransition);
        CHECK(!plan({7}, t).second.Passes.back().IsPresent);
        CHECK(plan({1, 3}, t).second.Passes.back().Fx.empty());
        PlanInput n;                                                    // the same chains without a transition are unchanged
        CHECK(plan({1, 3}, n).first == "1+3" && plan({1, 7}, n).first == "1|B7|-");
    }

    // Stage 06: a multi pass effect is a node of its own at its real position; like a blur it ends the chain with a present pass
    {
        CHECK(plan({9}).first == "9#5|-");
        CHECK(plan({1, 9}).first == "1|9#5|-");
        CHECK(plan({9, 1}).first == "9#5|1");
        CHECK(plan({1, 3, 9, 6, 3}).first == "1+3|9#5|6+3");
        CHECK(plan({2, 9, 4}).first == "2|9#5|4");
        CHECK(plan({9, 9}).first == "9#5|9#5|-");
        CHECK(plan({9, 8}).first == "9#5|-");
        CHECK(plan({9}).second.Passes[0].IsMulti && plan({9}).second.Passes[0].SubPasses == 5 && !plan({9}).second.Passes[0].IsHost);
        CHECK(plan({9}).second.TexturePasses() == 1);
        PlanInput t; t.InTransition = true;
        CHECK(plan({1, 9}, t).first == "1|9#5|T");
        CHECK(plan({1, 7, 9}).first == "1|B7|9#5|-");
    }

    // a 64 effect chain, all heads: 64 passes
    {
        std::vector<int> ids(64, 4);
        CHECK(plan(ids).second.Passes.size() == 64);
    }

    std::printf(g_fail ? "\n%d CHECK(S) FAILED\n" : "\nall checks passed\n", g_fail);
    return g_fail ? 1 : 0;
}
