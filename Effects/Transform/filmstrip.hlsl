// 35mm Filmstrip Sprockets: moving cinema filmstrip with perforated sprocket holes.
// sparky:frame
float4 Effect(EffectInput e)
{
    float spd = e.values.x / 100.0;
    float bord = clamp(e.values.y / 100.0, 0.04, 0.25);

    float y = frac(e.uv.y + e.time * spd * 0.35);
    float inTrack = step(bord, e.uv.x) * step(e.uv.x, 1.0 - bord);
    float div = step(0.03, y) * step(y, 0.97);
    float3 pic = Fetch(saturate(float2((e.uv.x - bord) / max(1.0 - 2.0 * bord, 0.1), y))).rgb;

    float spX = (e.uv.x < 0.5) ? e.uv.x : (1.0 - e.uv.x);
    float sprock = SpSdRoundBox(float2(spX - bord * 0.5, frac(y * 6.0) - 0.5), float2(bord * 0.25, 0.28), 0.02);
    float hole = 1.0 - smoothstep(0.0, 0.015, sprock);

    float3 strip = lerp(float3(0.05, 0.05, 0.06), float3(0.85, 0.85, 0.82), hole);
    return float4(lerp(strip, pic, inTrack * div), e.color.a);
}
