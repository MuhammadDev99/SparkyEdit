// Diamond Crystal Prism: triangular facets with RGB spectral dispersion & sparkle.
// values : x Facet Count   y Refraction (%)   z Dispersion (%)   w Sparkle (%)
// values2: x Speed (%)     y Mix (%)
// sparky:frame

float4 Effect(EffectInput e)
{
    float count  = max(e.values.x, 3.0);
    float refr   = (e.values.y / 100.0) * 0.045;
    float disp   = saturate(e.values.z / 100.0) * 0.45;
    float spark  = e.values.w / 100.0;
    float spd    = e.values.y * 0.0 + e.values2.x / 100.0;
    float mixAmt = saturate(e.values2.y / 100.0);

    float2 p = float2(e.uv.x * e.aspect, e.uv.y) * count;
    // Skew into equilateral triangle grid
    float2 s = float2(p.x - p.y * 0.57735, p.y * 1.1547);
    float2 cell = floor(s);
    float2 f = frac(s);
    float  triId = (f.x + f.y > 1.0) ? 1.0 : 0.0;
    float  hash = SpHash13(float3(cell, triId));

    float2 dir = SpHash22(cell + triId * 17.0) - 0.5;
    float2 off = dir * refr * float2(1.0 / max(e.aspect, 0.1), 1.0);

    float3 col = float3(
        Fetch(saturate(e.uv + off * (1.0 + disp))).r,
        Fetch(saturate(e.uv + off)).g,
        Fetch(saturate(e.uv + off * (1.0 - disp))).b
    );

    float edge = min(min(f.x, f.y), abs(1.0 - f.x - f.y));
    float facetRim = 1.0 - smoothstep(0.0, 0.08, edge);
    float glint = pow(0.5 + 0.5 * sin(hash * 24.0 + e.time * spd * 3.0), 8.0) * spark;

    col = saturate(col + (facetRim * 0.35 + glint * 0.45));
    return float4(lerp(e.color.rgb, col, mixAmt), e.color.a);
}
