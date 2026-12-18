// Velvet Glamour Soften: Orton-style Hollywood portrait bloom.
// sparky:multipass
// sparky:linear
float4 Soft(EffectInput e)
{
    float3 lin = SpSrgbToLinear(max(FetchPremul(e.uv).rgb, 0.0));
    return float4(lin * smoothstep(0.1, 0.85, SpLuma(lin)), 1.0);
}
float4 Blur(EffectInput e)
{
    float2 px = PassTexel() * 2.5 * (e.values.y / 100.0);
    float3 sum = float3(0.0, 0.0, 0.0);
    float wSum = 0.0;
    [unroll] for (int y = -1; y <= 1; y++)
    {
        [unroll] for (int x = -1; x <= 1; x++)
        {
            float w = exp(-0.35 * (float)(x * x + y * y));
            sum += Fetch(e.uv + float2(x, y) * px).rgb * w;
            wSum += w;
        }
    }
    return float4(sum / wSum, 1.0);
}
float4 Final(EffectInput e)
{
    float glow = e.values.x / 100.0;
    float warm = e.values.z / 100.0;
    float mixA = saturate(e.values.w / 100.0);
    float3 lin = SpSrgbToLinear(max(e.color.rgb, 0.0));
    float3 vel = FetchPass(SPARKY_PASS_BLUR, e.uv).rgb * glow;
    vel.r *= 1.0 + warm * 0.25;
    vel.b *= 1.0 - warm * 0.22;
    float3 outLin = SpTonemapAgx(max(lin + vel * 0.65 * e.color.a, 0.0) * 1.15);
    float3 rgb = SpDither8(SpLinearToSrgb(saturate(outLin)), SpUvToPixel(e.uv, e.aspect, 1080.0));
    return float4(lerp(e.color.rgb, rgb, mixA), e.color.a);
}
