// Aurora Borealis Curtains: flowing domain-warped northern lights.
// values : xyzw Color 1
// values2: xyzw Color 2
// values3: x Intensity (%)   y Speed (%)   z Scale   w Height (%)
// values4: x Vertical Pos (%)
// sparky:frame
// sparky:pointwise

float4 Effect(EffectInput e)
{
    float inten  = e.values3.x / 100.0;
    float spd    = e.values3.y / 100.0;
    float scale  = e.values3.z;
    float hBand  = max(e.values3.w / 100.0, 0.1);
    float vPos   = e.values4.x / 100.0;

    float t = e.time * spd * 0.35;
    float2 p = float2(e.uv.x * e.aspect * scale, e.uv.y * 1.4);

    float wave = SpFbm(float2(p.x + t * 0.4, t * 0.25), 3);
    float curtain = SpRidged(float2(p.x * 1.2 + wave * 1.5, p.y * 0.25 - t * 0.2), 3);
    curtain = pow(saturate(curtain), 1.6);

    float vDist = (e.uv.y - vPos) / hBand;
    float vMask = exp(-vDist * vDist * 3.5);

    float3 col = lerp(e.values.rgb, e.values2.rgb, saturate(wave * 1.3 - 0.15));
    float3 auroraLight = col * curtain * vMask * inten * 1.35;

    float3 rgb = SpBlendScreen(e.color.rgb, saturate(auroraLight * e.color.a));
    rgb = SpDither8(rgb, SpUvToPixel(e.uv, e.aspect, 1080.0));
    return float4(rgb, e.color.a);
}
