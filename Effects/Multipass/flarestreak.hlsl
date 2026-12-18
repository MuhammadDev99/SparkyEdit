// Diagonal Prism Streak: angled crystalline highlight streaks in linear HDR.
// sparky:multipass
// sparky:linear
float4 Bright(EffectInput e)
{
    float3 lin = SpSrgbToLinear(max(FetchPremul(e.uv).rgb, 0.0));
    float thr = e.values2.x / 100.0;
    float lum = max(lin.r, max(lin.g, lin.b));
    return float4(lin * smoothstep(thr * 0.6, thr + 0.25, lum), 1.0);
}
float4 Streak(EffectInput e)
{
    float lenF = (e.values2.y / 100.0) * 0.018;
    float ang = radians(e.values2.z);
    float2 dir = float2(cos(ang) / max(e.aspect, 0.1), sin(ang));
    float3 sum = float3(0.0, 0.0, 0.0);
    [unroll] for (int i = -8; i <= 8; i++)
    {
        float fi = (float)i;
        sum += Fetch(saturate(e.uv + dir * fi * lenF)).rgb * exp(-abs(fi) * 0.25);
    }
    return float4(sum * 0.16 * SpSrgbToLinear(max(e.values.rgb, 0.0)), 1.0);
}
float4 Final(EffectInput e)
{
    float inten = e.values2.w / 100.0;
    float3 lin = SpSrgbToLinear(max(e.color.rgb, 0.0)) + FetchPass(SPARKY_PASS_STREAK, e.uv).rgb * inten * e.color.a;
    float3 outLin = SpTonemapAgx(max(lin, 0.0) * 1.15);
    float3 rgb = SpDither8(SpLinearToSrgb(saturate(outLin)), SpUvToPixel(e.uv, e.aspect, 1080.0));
    return float4(rgb, e.color.a);
}
