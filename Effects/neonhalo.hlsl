// sparky:multipass
// Multi-pass neon edge extraction and glowing halo

#ifdef SPARKY_PASS_EDGES
float4 PassEdges(EffectInput e)
{
    float thresh = e.Param(0, 22.0) * 0.01;
    float2 px = e.texelSize * 1.5;
    float3 cL = e.Sample(e.uv - float2(px.x, 0.0)).rgb;
    float3 cR = e.Sample(e.uv + float2(px.x, 0.0)).rgb;
    float3 cU = e.Sample(e.uv - float2(0.0, px.y)).rgb;
    float3 cD = e.Sample(e.uv + float2(0.0, px.y)).rgb;
    float grad = length(cR - cL) + length(cD - cU);
    float edge = smoothstep(thresh, thresh + 0.35, grad);
    float3 neonCol = e.ParamColor(4, float3(0.15, 0.92, 1.0)).rgb;
    float3 srcCol = e.Sample(e.uv).rgb;
    float3 tint = lerp(neonCol, normalize(srcCol + 0.05) * 1.2, 0.35);
    return float4(tint * edge, 1.0);
}
#endif

#ifdef SPARKY_PASS_GLOW_H
float4 PassGlowH(EffectInput e)
{
    float spread = e.Param(1, 12.0);
    float2 stepUv = float2(e.texelSize.x * spread * 0.3, 0.0);
    float3 acc = float3(0.0, 0.0, 0.0);
    float wSum = 0.0;
    [unroll]
    for (int i = -4; i <= 4; i++)
    {
        float w = exp(-0.12 * float(i * i));
        acc += e.Sample(e.uv + stepUv * float(i)).rgb * w;
        wSum += w;
    }
    return float4(acc / wSum, 1.0);
}
#endif

#ifdef SPARKY_PASS_GLOW_V
float4 PassGlowV(EffectInput e)
{
    float spread = e.Param(1, 12.0);
    float2 stepUv = float2(0.0, e.texelSize.y * spread * 0.3);
    float3 acc = float3(0.0, 0.0, 0.0);
    float wSum = 0.0;
    [unroll]
    for (int i = -4; i <= 4; i++)
    {
        float w = exp(-0.12 * float(i * i));
        acc += e.Sample(e.uv + stepUv * float(i)).rgb * w;
        wSum += w;
    }
    return float4(acc / wSum, 1.0);
}
#endif

#ifdef SPARKY_PASS_COMP
float4 PassComp(EffectInput e)
{
    float intensity = e.Param(2, 140.0) * 0.01;
    float dimBg     = e.Param(3, 25.0) * 0.01;
    float4 src  = e.SampleSrc(e.uv);
    float3 core = e.SamplePass(0, e.uv).rgb;
    float3 halo = e.SamplePass(2, e.uv).rgb;
    float3 col  = src.rgb * (1.0 - dimBg * 0.6) + (core * 0.7 + halo * 1.4) * intensity;
    return float4(lerp(src.rgb, saturate(col), e.master), src.a);
}
#endif
