// Petzval Swirly Bokeh: sharp center + tangential periphery bokeh swirl.
// values : x Swirl Amount (%)   y Center Sharp (%)   z Highlight Boost (%)   w Vignette (%)
// values2: x Mix (%)
// sparky:frame

float4 Effect(EffectInput e)
{
    float swirl  = (e.values.x / 100.0) * 0.08;
    float cSharp = clamp(e.values.y / 100.0, 0.05, 0.85);
    float hiB    = e.values.z / 100.0;
    float vig    = saturate(e.values.w / 100.0);
    float mixAmt = saturate(e.values2.x / 100.0);

    float2 p = SpCentered(e.uv, e.aspect);
    float  r = length(p);
    float  falloff = smoothstep(cSharp * 0.5, 0.65, r);
    float2 tang = (r > 1e-4) ? float2(-p.y, p.x) / r : float2(0.0, 0.0);
    tang *= float2(1.0 / max(e.aspect, 0.1), 1.0);

    float3 sum = float3(0.0, 0.0, 0.0);
    float  wSum = 0.0;
    [unroll] for (int i = -5; i <= 5; i++)
    {
        float fi = (float)i / 5.0;
        float3 s = Fetch(saturate(e.uv + tang * fi * swirl * falloff)).rgb;
        float  w = 1.0 + pow(SpLuma(s), 3.0) * hiB * 4.0;
        sum  += s * w;
        wSum += w;
    }

    float3 outRgb = (sum / max(wSum, 1e-4)) * SpVignette(e.uv, e.aspect, vig * 0.65, 0.55);
    return float4(lerp(e.color.rgb, saturate(outRgb), mixAmt), e.color.a);
}
