// Live Optical Anamorphic Flare: horizontal streaks + mirrored lens ghosts in linear HDR.
// values : xyzw Flare Color
// values2: x Threshold (%)   y Streak Length (%)   z Ghost Intensity (%)   w Intensity (%)
// sparky:multipass
// sparky:linear

float4 Bright(EffectInput e)
{
    float3 lin = SpSrgbToLinear(max(FetchPremul(e.uv).rgb, 0.0));
    float  thr = e.values2.x / 100.0;
    float  lum = max(lin.r, max(lin.g, lin.b));
    float  k   = smoothstep(thr * 0.65, thr + 0.25, lum);
    return float4(lin * k, 1.0);
}

float4 Flare(EffectInput e)
{
    float  lenF   = (e.values2.y / 100.0) * 0.025;
    float  ghostA = e.values2.z / 100.0;
    float3 fCol   = SpSrgbToLinear(max(e.values.rgb, 0.0));

    float3 streak = float3(0.0, 0.0, 0.0);
    [unroll] for (int i = -8; i <= 8; i++)
    {
        float fi = (float)i;
        float w = exp(-abs(fi) * 0.28);
        streak += Fetch(saturate(e.uv + float2(fi * lenF, 0.0))).rgb * w;
    }
    streak *= 0.14 * fCol;

    // Mirrored optical ghost reflections across lens center
    float2 gDir = float2(0.5, 0.5) - e.uv;
    float3 ghosts = float3(0.0, 0.0, 0.0);
    ghosts += Fetch(saturate(float2(0.5, 0.5) + gDir * 0.65)).rgb * float3(0.4, 0.8, 1.2) * 0.45;
    ghosts += Fetch(saturate(float2(0.5, 0.5) + gDir * 1.15)).rgb * float3(1.1, 0.6, 0.9) * 0.35;
    ghosts += Fetch(saturate(float2(0.5, 0.5) - gDir * 0.45)).rgb * float3(0.9, 0.8, 0.4) * 0.30;

    return float4(streak + ghosts * ghostA, 1.0);
}

float4 Final(EffectInput e)
{
    float inten = e.values2.w / 100.0;
    float3 lin  = SpSrgbToLinear(max(e.color.rgb, 0.0));
    float3 flr  = FetchPass(SPARKY_PASS_FLARE, e.uv).rgb * inten;

    float3 outLin = lin + flr * e.color.a;
    outLin = SpTonemapAgx(max(outLin, 0.0) * 1.15);

    float3 rgb = SpLinearToSrgb(saturate(outLin));
    rgb = SpDither8(rgb, SpUvToPixel(e.uv, e.aspect, 1080.0));
    return float4(rgb, e.color.a);
}
