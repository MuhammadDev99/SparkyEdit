// Sumi-e Ink Wash: black ink wash with bleeding edges & rice-paper fibers.
// sparky:frame
float4 Effect(EffectInput e)
{
    float bleed = (e.values.x / 100.0) * 0.008;
    float contr = e.values.y / 100.0;
    float grain = saturate(e.values.z / 100.0);
    float mixA = saturate(e.values.w / 100.0);

    float2 p = float2(e.uv.x * e.aspect, e.uv.y);
    float2 flow = SpCurl(p * 8.0, 0.0) * bleed;
    float luma = SpLuma(Fetch(saturate(e.uv + flow)).rgb);
    luma = saturate((luma - 0.5) * contr + 0.5);
    float tooth = (SpFbm(p * 55.0, 3) - 0.5) * 0.14 * grain;
    float3 paper = saturate(float3(0.95, 0.92, 0.86) + tooth);
    float3 outRgb = lerp(float3(0.05, 0.05, 0.06), paper, luma);
    return float4(lerp(e.color.rgb, outRgb, mixA), e.color.a);
}
