// Kinetic Op-Art Illusion: high-contrast undulating optical wave stripes.
// values : xyzw Color 1
// values2: xyzw Color 2
// values3: x Frequency   y Warp (%)   z Speed (%)   w Mix (%)
// sparky:frame

float4 Effect(EffectInput e)
{
    float freq   = max(e.values3.x, 4.0);
    float warp   = (e.values3.y / 100.0) * 1.4;
    float spd    = e.values3.z / 100.0;
    float mixAmt = saturate(e.values3.w / 100.0);

    float luma = SpLuma(e.color.rgb);
    float2 p = SpCentered(e.uv, e.aspect);
    float  wave = sin(p.x * freq + luma * 6.28318 * warp + sin(p.y * 8.0 + e.time * spd * 2.0) * 1.6);
    float  stripe = smoothstep(-0.15, 0.15, wave);

    float3 outRgb = lerp(e.values.rgb, e.values2.rgb, stripe);
    return float4(lerp(e.color.rgb, outRgb, mixAmt), e.color.a);
}
