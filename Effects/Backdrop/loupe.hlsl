// Magnifying Glass Loupe: convex optical magnifying lens over the canvas backdrop.
// values : xyzw Rim Color
// values2: x Magnification (x)   y Curvature (%)   z Chroma (%)   w Specular (%)
// values3: x Rim Width (%)       y Rim Glow (%)
// sparky:backdrop
// sparky:backdrop-reach 30

float4 Effect(EffectInput e)
{
    if (HasBackdrop() < 0.5)
        return e.color;

    float mag      = max(e.values2.x, 1.0);
    float curve    = saturate(e.values2.y / 100.0);
    float chroma   = saturate(e.values2.z / 100.0) * 0.012;
    float specAmt  = saturate(e.values2.w / 100.0);
    float rimW     = max(e.values3.x / 100.0, 0.002);
    float rimGlow  = saturate(e.values3.y / 100.0);

    float2 p = e.uv - 0.5;
    float  r = length(float2(p.x * e.aspect, p.y));
    float  zoom = 1.0 / mag;
    float  barrel = 1.0 - curve * 0.35 * (r * r);
    float2 sampleUv = 0.5 + p * zoom * barrel;

    float2 dir = (r > 1e-4) ? normalize(p) : float2(0.0, 0.0);
    float2 cOff = dir * chroma * r;

    float cr = FetchBackdrop(sampleUv + cOff).r;
    float cg = FetchBackdrop(sampleUv).g;
    float cb = FetchBackdrop(sampleUv - cOff).b;
    float3 glass = float3(cr, cg, cb);

    // Alpha gradient rim for glass bezel & highlight
    float2 px = float2(rimW / max(e.aspect, 0.1), rimW);
    float  aR = Fetch(e.uv + float2(px.x, 0.0)).a;
    float  aL = Fetch(e.uv - float2(px.x, 0.0)).a;
    float  aD = Fetch(e.uv + float2(0.0, px.y)).a;
    float  aU = Fetch(e.uv - float2(0.0, px.y)).a;
    float2 grad = float2(aR - aL, aD - aU);
    float  edge = saturate(length(grad));

    // Curved dome specular reflection
    float dome = saturate(dot(normalize(float3(-p.x * 2.2, -p.y * 2.2, 0.85)), normalize(float3(0.45, 0.6, 0.65))));
    glass += pow(dome, 14.0) * specAmt * 0.55;
    glass = lerp(glass, e.values.rgb, edge * rimGlow * 0.75);

    return float4(saturate(glass), e.color.a);
}
