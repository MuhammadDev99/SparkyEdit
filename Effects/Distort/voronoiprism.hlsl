// Voronoi Crystal Prism: organic crystal facets with refraction, RGB dispersion, edge glints.
// values : x Scale   y Refraction (%)   z Dispersion (%)   w Edge Glint (%)
// values2: x Animate (%)   y Mix (%)
// sparky:frame

float4 Effect(EffectInput e)
{
    float scale  = max(e.values.x, 2.0);
    float refr   = (e.values.y / 100.0) * 0.045;
    float disp   = saturate(e.values.z / 100.0) * 0.45;
    float glint  = e.values.w / 100.0;
    float anim   = e.values2.x / 100.0;
    float mixAmt = saturate(e.values2.y / 100.0);

    float2 p = float2(e.uv.x * e.aspect, e.uv.y) * scale;
    float3 vor = SpVoronoi(p + float2(sin(e.time * anim) * 0.25, cos(e.time * anim * 0.8) * 0.25) * step(0.01, anim));

    float2 dir = SpHash22(float2(vor.z * 19.3, vor.z * 37.1)) - 0.5;
    float2 off = dir * refr * float2(1.0 / max(e.aspect, 0.1), 1.0);

    float3 col = float3(
        Fetch(saturate(e.uv + off * (1.0 + disp))).r,
        Fetch(saturate(e.uv + off)).g,
        Fetch(saturate(e.uv + off * (1.0 - disp))).b
    );

    float edge = 1.0 - smoothstep(0.01, 0.12, vor.y - vor.x);
    col = saturate(col + edge * glint * 0.45);
    return float4(lerp(e.color.rgb, col, mixAmt), e.color.a);
}
