// Shaders/MultiPassShaders.h: the HLSL a pass of a MULTI PASS effect (Stage 06 of the VFX unlock plan, `"passes"` in a .speffect) gets on top of the usual effect declarations.
//
// A multi pass effect is ONE .hlsl file with one function per pass: `float4 Bright(EffectInput e)`, `float4 Down(EffectInput e)` ... (the names the .speffect's "passes" give as "entry"). Every pass is compiled as its own
// pixel shader (Pipelines/EffectPipeline.cpp GetSubPassPso): the multi pass head (picture space Fetch) + kPSEffectDecl + the Sparky library + kPSMultiPassDecl + the file (wrapped) + a generated main that calls the
// pass's entry. Frame/MultiPass.cpp draws the passes into textures of their own. What a pass sees:
//     Fetch(uv)                  the pass's INPUT (the effect's input picture, or an earlier pass), straight alpha. Values above 1.0 are kept (SPARKY_HDR_FETCH is always on for these shaders).
//     FetchPremul(uv)            the same, premultiplied (what a blur or a downsample should average: no dark fringes)
//     FetchPass(SPARKY_PASS_X, uv) / FetchPassPremul(...)   an EXTRA pass of this pass ("extra": ["x"]), bound as a texture. SPARKY_PASS_<NAME> is defined for EVERY pass of the effect, so a file can name any pass in
//                                any of its functions; a pass that is not an extra of the running one reads transparent black.
//     PassTexel()                1 / the size of this pass's own target (one texel, for kernel offsets). PassSize() = the size in texels.
//     e.uv                       0..1 over the picture, as in every effect
// Constants a node uses (Consts, Internal/Types.h): g_Trans.xy = the room around the picture of every texture of the node (they all cover the same extent as the node's input), g_Trans.zw = PassTexel;
// g_FxIn.zw = the same room. Extras travel as g_TexB, g_TexC and (the third) g_AuxMatte (so an effect with `sparky:matte` may have two extras per pass at most: the C# side checks it).
// The strength and the mask of the effect are mixed in by the generated main of the FINAL pass (original = what that pass reads as its input: let the final pass read `source`).
#pragma once

#include <cctype>
#include <string>

inline constexpr const char* kSparkyMultiPassMarker = "sparky:multipass";

inline constexpr const char* kPSMultiPassDecl = R"(
// ---- Multi pass effects (Stage 06) ----
float2 PassTexel() { return g_Trans.zw; }
float2 PassSize()  { return 1.0 / max(g_Trans.zw, float2(0.000001, 0.000001)); }

// picture units -> the uv of every texture of the node (they all cover the node's input extent: picture + room)
float2 SparkyPassUv(float2 uv)
{
    return (g_Trans.x <= 0.0 && g_Trans.y <= 0.0) ? uv : (uv - 0.5) / (1.0 + 2.0 * g_Trans.xy) + 0.5;
}

float4 FetchPremul(float2 uv)
{
    float4 c = Fetch(uv);
    return float4(c.rgb * c.a, c.a);
}

// An extra texture, premultiplied, as stored. Transparent black outside the picture + room.
float4 FetchPassPremul(int pass, float2 uv)
{
    float2 tuv    = SparkyPassUv(uv);
    bool   inside = all(tuv >= 0.0) && all(tuv <= 1.0);
    float2 s      = saturate(tuv);
    float4 r      = float4(0.0, 0.0, 0.0, 0.0);
    if (pass == SPARKY_EXTRA0)
        r = g_TexB.SampleLevel(g_Sampler, s, 0);
    else if (pass == SPARKY_EXTRA1)
        r = g_TexC.SampleLevel(g_Sampler, s, 0);
    else if (pass == SPARKY_EXTRA2)
        r = g_AuxMatte.SampleLevel(g_Sampler, s, 0);
    return inside ? r : float4(0.0, 0.0, 0.0, 0.0);
}

// The same with straight alpha (rgb above 1.0 survives)
float4 FetchPass(int pass, float2 uv)
{
    float4 p = FetchPassPremul(pass, uv);
    return float4(p.a > 0.0001 ? p.rgb / p.a : float3(0.0, 0.0, 0.0), p.a);
}
)";

// "bright" -> "BRIGHT", anything that is not a letter or digit becomes '_'
inline std::string SparkyPassMacroName(const std::string& name)
{
    std::string s;
    for (char c : name)
        s += std::isalnum((unsigned char)c) ? (char)std::toupper((unsigned char)c) : '_';
    return s;
}
