// Mirror Wall Grid: beveled glass mirror tiles with per-tile offset & zoom.
// values : x Columns   y Offset (%)   z Tile Zoom (%)   w Bevel (%)
// values2: x Gap (%)   y Animate (%)  z Mix (%)
// sparky:frame

float4 Effect(EffectInput e)
{
    float cols   = max(floor(e.values.x + 0.5), 2.0);
    float offAmt = (e.values.y / 100.0) * 0.08;
    float zoom   = max(e.values.z / 100.0, 0.2);
    float bevel  = saturate(e.values.w / 100.0);
    float gap    = saturate(e.values2.x / 100.0) * 0.15;
    float anim   = e.values2.y / 100.0;
    float mixAmt = saturate(e.values2.z / 100.0);

    float2 grid = float2(cols, max(round(cols / max(e.aspect, 0.1)), 1.0));
    float2 cell = floor(e.uv * grid);
    float2 f    = frac(e.uv * grid) - 0.5;

    float2 rnd = SpHash22(cell) - 0.5;
    float2 sway = float2(sin(e.time * anim * 2.0 + rnd.x * 12.0), cos(e.time * anim * 1.7 + rnd.y * 12.0)) * 0.35 * step(0.01, anim);
    float2 tileOff = (rnd + sway) * offAmt;

    float2 sampleUv = saturate(e.uv + tileOff - f * ((zoom - 1.0) / zoom) / grid);
    float3 col = Fetch(sampleUv).rgb;

    // Beveled mirror rim + dark gap
    float dEdge = max(abs(f.x), abs(f.y));
    float rim   = smoothstep(0.42, 0.49, dEdge) * bevel * 0.35;
    float inTile = 1.0 - smoothstep(0.5 - gap - 0.01, 0.5 - gap, dEdge);
    col = saturate(col + rim) * inTile;

    return float4(lerp(e.color.rgb, col, mixAmt), e.color.a);
}
