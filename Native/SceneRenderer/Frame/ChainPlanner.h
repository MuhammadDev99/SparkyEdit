// Frame/ChainPlanner.h: the effect chain planner (docs/writing-effects.md). PURE CPU code: no GPU, no renderer state, so it can be reasoned about and tested on its own
// (see Dev/ChainPlannerTest.cpp). Two jobs:
//   1. ClassifyEffectSource: what kind of effect is this HLSL (does it sample its input at other places = it needs its input as a texture, does it use pad, is it animated ...).
//   2. PlanChain: how a layer's chain would be split into passes (one pass = an optional "head" effect that samples its input + the pointwise effects fused behind it).
// Frame/PassExecutor.cpp and Frame/InlinePasses.cpp draw every layer from its plan.
#pragma once

#include <functional>
#include <string>
#include <vector>

// What the planner needs to know about one registered effect. Filled from ShaderEffect (Internal/Types.h).
struct FxClass
{
    bool Known        = false; // the effect is registered
    bool Failed       = false; // it does not compile: it is left out of every chain
    bool SamplesInput = false; // it calls Fetch(...) (comments stripped): it must be the FIRST effect of its pass so that its input exists as a texture
    bool UsesPad      = false; // marker sparky:pad
    bool Animated     = false; // uses e.time, or the host rewrites its values every frame (sparky:motion / sparky:automotion)
    bool IsHostPass   = false; // Gaussian Blur: a native pass, not a shader effect
    int  SubPasses    = 0;     // Stage 06: > 0 = a MULTI PASS effect (.speffect "passes"): a NODE of the chain that runs this many sub-passes on textures of its own (Frame/MultiPass.cpp)
};

// The result of looking at one effect's HLSL source (the FINAL source as registered, i.e. after the C# strength / pad wrapper).
struct EffectSourceInfo
{
    bool        SamplesInput    = false; // see FxClass; false when sparky:pointwise is set and every Fetch is Fetch(e.uv)
    bool        UsesPad         = false;
    bool        Animated        = false;
    bool        IsHostPass      = false;
    bool        PointwiseMarker = false; // the source carries sparky:pointwise
    int         FetchCalls      = 0;     // real Fetch( calls (comments stripped)
    int         FetchOtherArgs  = 0;     // of those, calls whose argument is not exactly e.uv
    std::string Warning;                 // non empty: something the effect author should look at (logged once at registration)
};

// Replaces every // and /* */ comment with spaces (line structure kept). Every effect file has "Fetch(uv)" in its header comment, so a text search on the raw source finds it in all of them.
std::string StripShaderComments(const std::string& src);

EffectSourceInfo ClassifyEffectSource(const std::string& source);

// One line per effect for the EffectPerformance log: "id=5 samples=1 fetchCalls=9 pad=0 anim=0 host=0 pointwiseMarker=0"
std::string FormatEffectClass(int id, const EffectSourceInfo& info);

// ---- the planner ----

enum class PlanSource
{
    Flat,    // a picture layer (video, image, zero copy)
    Text,    // a GPU text layer
    Adjust,  // an adjustment layer (the source is a snapshot of the canvas)
    Isolate, // an isolated 3D object (the source is the isolate target)
};

struct PlanInput
{
    const int* FxIds         = nullptr; // chain order, host effect indices
    int        Count         = 0;
    PlanSource Source        = PlanSource::Flat;
    bool       InTransition  = false;   // the layer is inside a shader transition: the plan ends with a transition pass (Stage 7: effects first, then the transition)
    bool       DepthOrView   = false;   // a 3D scene picture / the scene view: the final pass is depth tested (Stage 5)
    bool       DepthGrid     = false;   // Stage 10: the layer is drawn as a depth displaced GRID: every effect pass writes a texture and the last pass is an empty "present" the grid draw reads, so the effects run on the flat picture first
};

struct PlanPass
{
    int  FirstFx   = 0;     // chain index of the first effect of the pass (the head when there is one)
    int  Count     = 0;     // effects of the pass (chain indices FirstFx .. FirstFx + Count - 1; failed ones are never part of a pass but may sit between them, see Fx)
    int  Head      = -1;    // chain index of the head effect (an effect that samples its input), -1 = a purely pointwise pass
    bool IsHost    = false; // a host pass node (Gaussian Blur)
    bool IsMulti   = false; // Stage 06: a multi pass effect NODE (Fx = its one chain index). Like a host pass it reads the picture before it and writes textures of its own; nothing is fused into or behind it
    int  SubPasses = 0;     // Stage 06: sub-passes of the node (IsMulti only)
    bool IsPresent = false; // an empty pass that only copies the previous texture onto the canvas (a host or multi pass node that ends the chain)
    bool IsTransition = false; // Stage 7: the layer's transition, drawn onto the canvas reading the texture the effects made (no effect of its own: Fx is empty)
    std::vector<int> Fx;    // chain indices of the effects of this pass in order (failed / unknown effects left out)
};

struct PassPlan
{
    std::vector<PlanPass> Passes;
    int         Skipped       = 0;   // effects left out (unknown or failed)
    int         PadFx         = 0;   // how many effects of the chain use pad (their rooms will be SUMMED, Stage 4)
    int  TexturePasses() const { return Passes.empty() ? 0 : (int)Passes.size() - 1; } // every pass but the last one writes a texture
};

using FxClassLookup = std::function<FxClass(int id)>;

PassPlan PlanChain(const PlanInput& in, const FxClassLookup& lookup);

// "7+12|B5|9+3" : passes separated by '|', effect ids of a pass joined by '+' (head first), B = host pass (Gaussian Blur), "<id>#<n>" = multi pass effect node with n sub-passes (Stage 06), "-" = present pass, "T" = the transition pass (Stage 7). Used by the log line.
std::string FormatPlan(const PassPlan& plan, const int* fxIds);

