// Crystalline Ice Freeze: jagged Voronoi ice crystals encroaching from frame borders.
// values : xyzw Ice Tint
// values2: x Freeze (%)   y Crystal Scale   z Refraction (%)   w Sparkle (%)
// values3: x Cold Grade (%)   y Mix (%)
// sparky:frame

float4 Effect(EffectInput e)
{
    float freeze = saturate(e.values2.x / 100.0);
    float scale  = max(e.values2.y, 2.0);
    float refr   = (e.values2.z / 100.0) * 0.022;
    float spark  = e.values2.w / 100.0;
    float cold   = saturate(e.values3.x / 100.0);
    float mixAmt = saturate(e.values3.y / 100.0);

    float2 p = float2(e.uv.x * e.aspect, e.uv.y) * scale;
    float3 vor = SpVoronoi(p + SpFbm(p * 0.4, 2) * 0.35);
    float  crystEdge = 1.0 - smoothstep(0.02, 0.22, vor.y - vor.x);

    float  borderDist = min(min(e.uv.x, 1.0 - e.uv.x), min(e.uv.y, 1.0 - e.uv.y));
    float  frostNoise = SpFbm(p * 0.65, 3) * 0.28;
    float  iceMask = smoothstep(freeze * 0.72 + 0.05, freeze * 0.72 - 0.18, borderDist + frostNoise - 0.12);
    iceMask = saturate(iceMask * step(0.01, freeze));

    float2 cOff = (SpHash22(float2(vor.z * 23.0, vor.z * 41.0)) - 0.5) * refr * iceMask;
    float3 col  = Fetch(saturate(e.uv + cOff)).rgb;

    float3 coldCol = lerp(col, col * e.values.rgb * 1.25, cold * 0.55);
    float3 frost   = lerp(coldCol, e.values.rgb * (0.7 + 0.45 * crystEdge), iceMask * 0.78);
    float  glint   = pow(SpHash12(floor(p * 3.0)), 14.0) * iceMask * spark * 1.8;
    frost = saturate(frost + crystEdge * iceMask * 0.35 + glint);

    return float4(lerp(e.color.rgb, frost, mixAmt), e.color.a);
}
