// Vaporwave Dream: 90s pastel pink-cyan-lavender Mallsoft aesthetic.
// values : xyzw Shadow Color
// values2: xyzw Highlight Color
// values3: x Intensity (%)   y Cyan Boost (%)   z Haze (%)   w Scanlines (%)
// sparky:frame

float4 Effect(EffectInput e)
{
    float inten = saturate(e.values3.x / 100.0);
    float cyanB = saturate(e.values3.y / 100.0);
    float haze  = saturate(e.values3.z / 100.0);
    float scan  = saturate(e.values3.w / 100.0);

    float  cOff = 0.005 * inten;
    float3 src  = float3(
        Fetch(saturate(e.uv + float2( cOff, 0.0))).r,
        e.color.g,
        Fetch(saturate(e.uv - float2( cOff, 0.0))).b
    );

    float  luma = SpLuma(src);
    float3 duo  = lerp(e.values.rgb, e.values2.rgb, smoothstep(0.1, 0.9, luma));
    float3 midCyan = float3(0.18, 0.92, 0.96);
    duo = lerp(duo, midCyan, saturate(4.0 * luma * (1.0 - luma)) * cyanB * 0.55);

    float3 outRgb = lerp(src, duo, 0.72);
    outRgb += float3(0.32, 0.16, 0.42) * haze * 0.35;
    outRgb *= lerp(1.0, 0.78 + 0.22 * sin(e.uv.y * 320.0), scan);

    return float4(lerp(e.color.rgb, saturate(outRgb), inten), e.color.a);
}
