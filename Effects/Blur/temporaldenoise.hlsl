// Temporal Video Denoise: motion-aware bilateral temporal filter over frames -3..+3.
// values : x Strength (%)   y Motion Threshold (%)   z Frames (1..3)   w Chroma Boost (%)
// values2: x Detail Preserve (%)
// sparky:time(-3, 3)

float4 Effect(EffectInput e)
{
    if (HasTemporal() < 0.5)
        return e.color;

    float strength = saturate(e.values.x / 100.0);
    float thr      = max(e.values.y / 100.0, 0.005);
    int   radius   = clamp((int)(e.values.z + 0.5), 1, 3);
    float chromaB  = saturate(e.values.w / 100.0);
    float detail   = saturate(e.values2.x / 100.0);

    float3 center = e.color.rgb;
    float  cLuma  = SpLuma(center);
    float3 cChroma = center - cLuma;

    float3 sumRgb = center;
    float  sumW   = 1.0;

    float3 sumChroma = cChroma;
    float  sumCW     = 1.0;

    [unroll] for (int dt = -3; dt <= 3; dt++)
    {
        if (dt != 0)
        {
            float inRange = (abs(dt) <= radius) ? 1.0 : 0.0;
            float3 s = FetchAt(e.uv, dt).rgb;
            float  sLuma = SpLuma(s);

            float diffLuma = abs(sLuma - cLuma);
            float diffCol  = length(s - center) * 0.57735;
            float diff     = lerp(diffCol, diffLuma, detail * 0.5);

            float tWeight  = exp(-0.25 * (float)(dt * dt));
            float mWeight  = exp(-(diff * diff) / (2.0 * thr * thr));
            float w        = inRange * strength * tWeight * mWeight;

            sumRgb += s * w;
            sumW   += w;

            float cw = inRange * saturate(strength + chromaB * 0.5) * tWeight * exp(-(diffLuma * diffLuma) / (2.0 * thr * thr * (1.0 + chromaB * 2.5)));
            sumChroma += (s - sLuma) * cw;
            sumCW     += cw;
        }
    }

    float3 denoised = sumRgb / sumW;
    float  dLuma    = SpLuma(denoised);
    float3 dChroma  = sumChroma / sumCW;
    float3 finalRgb = lerp(denoised, dLuma + dChroma, chromaB * 0.75);

    return float4(saturate(finalRgb), e.color.a);
}
