// Origami Paper Fold: geometric folded-paper triangular planes & creases.
// values : x Fold Count   y Fold Depth (%)   z Warp (%)   w Crease Glow (%)
// values2: x Angle (deg)  y Mix (%)
// sparky:frame

float4 Effect(EffectInput e)
{
    float count  = max(floor(e.values.x + 0.5), 2.0);
    float depth  = saturate(e.values.y / 100.0);
    float warp   = (e.values.z / 100.0) * 0.025;
    float glow   = saturate(e.values.w / 100.0);
    float ang    = radians(e.values2.x);
    float mixAmt = saturate(e.values2.y / 100.0);

    float2 p = SpRotate(SpCentered(e.uv, e.aspect), ang) * count;
    float2 cell = floor(p);
    float2 f = frac(p);
    float  upper = step(f.x, f.y);
    float  checker = SpMod(cell.x + cell.y, 2.0);

    float2 facetDir = (upper > 0.5) ? float2(-0.7, 0.7) : float2(0.7, -0.7);
    if (checker > 0.5) facetDir = -facetDir;

    float2 sampleUv = saturate(e.uv + facetDir * warp);
    float3 col = Fetch(sampleUv).rgb;

    float shade = (upper > 0.5) ? (1.0 - depth * 0.25) : (1.0 + depth * 0.14);
    if (checker > 0.5) shade = 2.0 - shade;

    float crease = min(min(f.x, 1.0 - f.x), min(min(f.y, 1.0 - f.y), abs(f.x - f.y) * 0.7071));
    float creaseLine = (1.0 - smoothstep(0.0, 0.045, crease)) * glow * 0.35;

    float3 outRgb = saturate(col * shade + creaseLine);
    return float4(lerp(e.color.rgb, outRgb, mixAmt), e.color.a);
}
