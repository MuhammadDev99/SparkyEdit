// Step-Print Strobe Echo: color-coded temporal strobe echoes.
// values : xyzw Color A
// values2: xyzw Color B
// values3: x Stride (1..3)   y Intensity (%)   z Decay (%)   w Tint Mix (%)
// sparky:time(-10, 0)

float4 Effect(EffectInput e)
{
    if (HasTemporal() < 0.5)
        return e.color;

    int   stride  = clamp((int)(e.values3.x + 0.5), 1, 3);
    float inten   = e.values3.y / 100.0;
    float decay   = e.values3.z / 100.0;
    float tintMix = saturate(e.values3.w / 100.0);

    float3 outRgb = e.color.rgb;
    float  w = 1.0;

    [unroll] for (int i = 1; i <= 3; i++)
    {
        w *= decay;
        float3 s = FetchAt(e.uv, -i * stride).rgb;
        float3 tint = lerp(e.values.rgb, e.values2.rgb, (float)(i - 1) / 2.0);
        float3 tinted = lerp(s, tint * SpLuma(s) * 1.45, tintMix);
        outRgb = max(outRgb, tinted * w * inten);
    }

    return float4(saturate(outRgb), e.color.a);
}
