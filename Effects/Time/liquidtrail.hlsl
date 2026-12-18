// Liquid Motion Trail: curl-warped glowing temporal trails behind moving subjects.
// values : xyzw Trail Color
// values2: x Length (1..8)   y Warp (%)   z Decay (%)   w Intensity (%)
// values3: x Tint Amount (%)
// sparky:time(-8, 0)

float4 Effect(EffectInput e)
{
    if (HasTemporal() < 0.5)
        return e.color;

    int   len     = clamp((int)(e.values2.x + 0.5), 1, 8);
    float warp    = (e.values2.y / 100.0) * 0.015;
    float decay   = e.values2.z / 100.0;
    float inten   = e.values2.w / 100.0;
    float tintAmt = saturate(e.values3.x / 100.0);

    float3 outRgb = e.color.rgb;
    float  w = 1.0;

    [unroll] for (int i = 1; i <= 8; i++)
    {
        w *= decay;
        if (i <= len)
        {
            float2 flow = SpCurl(e.uv * 5.0 + (float)i * 0.4, e.time * 0.6) * warp * ((float)i * 0.35);
            float3 s = FetchAt(saturate(e.uv + flow), -i).rgb;
            float3 tinted = lerp(s, e.values.rgb * SpLuma(s) * 1.5, tintAmt);
            outRgb = max(outRgb, tinted * w * inten);
        }
    }

    return float4(saturate(outRgb), e.color.a);
}
