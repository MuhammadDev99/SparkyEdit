// Edge-Preserving Denoise: 5x5 bilateral filter with edge-aware sharpen & chroma smooth.
// sparky:frame
//
// values  : x Amount (%)  y Radius (px)  z Edge Threshold (%)  w Sharpen Edges (%)
// values2 : x Chroma Smooth (%)

float4 Effect(EffectInput e)
{
    float amt = saturate(e.values.x / 100.0);
    if (amt < 0.002)
        return e.color;

    float radPx  = clamp(e.values.y, 1.0, 12.0);
    float thresh = max(e.values.z / 100.0, 0.02);
    float sharp  = saturate(e.values.w / 100.0);
    float cSmth  = saturate(e.values2.x / 100.0);

    float2 texel = float2(1.0 / max(e.aspect * 1080.0, 1.0), 1.0 / 1080.0) * (radPx * 0.5);

    float3 c0 = e.color.rgb;
    float  l0 = SpLuma(c0);

    float3 sumC = float3(0.0, 0.0, 0.0);
    float  sumW = 0.0;
    float3 sumChroma = float3(0.0, 0.0, 0.0);
    float  sumChromaW = 0.0;

    float invRange2 = 1.0 / max(thresh * thresh * 0.35, 1e-4);

    [unroll] for (int dy = -2; dy <= 2; dy++)
    {
        [unroll] for (int dx = -2; dx <= 2; dx++)
        {
            float2 suv = saturate(e.uv + float2((float)dx, (float)dy) * texel);
            float3 s   = Fetch(suv).rgb;
            float3 d   = s - c0;
            float  spW = exp(-0.18 * (float)(dx * dx + dy * dy));
            float  rgW = exp(-dot(d, d) * invRange2);
            float  w   = spW * rgW;
            sumC += s * w;
            sumW += w;

            float  sl = SpLuma(s);
            float  cw = spW * exp(-(sl - l0) * (sl - l0) * invRange2 * 0.5);
            sumChroma += (s - sl.xxx) * cw;
            sumChromaW += cw;
        }
    }

    float3 denoised = sumC / max(sumW, 1e-4);

    if (cSmth > 0.005)
    {
        float  dl = SpLuma(denoised);
        float3 smoothC = sumChroma / max(sumChromaW, 1e-4);
        denoised = lerp(denoised, saturate(dl.xxx + smoothC), cSmth * 0.65);
    }

    if (sharp > 0.005)
    {
        float3 detail = c0 - denoised;
        float  edge   = saturate(length(detail) / thresh);
        denoised = saturate(denoised + detail * (sharp * edge * 0.85));
    }

    return float4(lerp(c0, denoised, amt), e.color.a);
}
