// sparky:multipass
// Multi-pass optical soft-focus diffusion

#ifdef SPARKY_PASS_BLUR_H
float4 PassBlurH(EffectInput e)
{
    float radius = e.Param(0, 10.0);
    float2 stepUv = float2(e.texelSize.x * radius * 0.25, 0.0);
    float3 acc = float3(0.0, 0.0, 0.0);
    float wSum = 0.0;
    [unroll]
    for (int i = -4; i <= 4; i++)
    {
        float w = exp(-0.14 * float(i * i));
        acc += e.Sample(e.uv + stepUv * float(i)).rgb * w;
        wSum += w;
    }
    return float4(acc / wSum, 1.0);
}
#endif

#ifdef SPARKY_PASS_BLUR_V
float4 PassBlurV(EffectInput e)
{
    float radius = e.Param(0, 10.0);
    float2 stepUv = float2(0.0, e.texelSize.y * radius * 0.25);
    float3 acc = float3(0.0, 0.0, 0.0);
    float wSum = 0.0;
    [unroll]
    for (int i = -4; i <= 4; i++)
    {
        float w = exp(-0.14 * float(i * i));
        acc += e.Sample(e.uv + stepUv * float(i)).rgb * w;
        wSum += w;
    }
    return float4(acc / wSum, 1.0);
}
#endif

#ifdef SPARKY_PASS_COMPOSITE
float4 PassComposite(EffectInput e)
{
    float diffusion = e.Param(1, 55.0) * 0.01;
    float highlight = e.Param(2, 35.0) * 0.01;
    float warmth    = e.Param(3, 15.0) * 0.01;

    float4 src  = e.SampleSrc(e.uv);
    float3 blur = e.SamplePass(1, e.uv).rgb;

    float luma = dot(blur, float3(0.299, 0.587, 0.114));
    float3 warmBlur = blur * lerp(float3(1.0, 1.0, 1.0), float3(1.08, 1.01, 0.92), warmth);

    float3 screenBlend = 1.0 - (1.0 - src.rgb) * (1.0 - warmBlur * highlight);
    float3 mixed = lerp(src.rgb, warmBlur, diffusion * 0.65);
    mixed = lerp(mixed, screenBlend, diffusion * 0.45 * smoothstep(0.25, 0.95, luma));

    return float4(lerp(src.rgb, saturate(mixed), e.master), src.a);
}
#endif
