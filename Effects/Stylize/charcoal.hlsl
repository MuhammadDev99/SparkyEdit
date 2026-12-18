// Charcoal & Chalk Noir: white chalk highlights on dark toned paper.
// values : xyzw Chalk Color
// values2: xyzw Paper Tone
// values3: x Chalk Glow (%)   y Edge Detail (%)   z Grain (%)   w Contrast (%)
// values4: x Mix (%)
// sparky:frame

float4 Effect(EffectInput e)
{
    float glow   = e.values3.x / 100.0;
    float edgeD  = e.values3.y / 100.0;
    float grain  = saturate(e.values3.z / 100.0);
    float contr  = e.values3.w / 100.0;
    float mixAmt = saturate(e.values4.x / 100.0);

    float2 px = float2(1.0 / (1280.0 * max(e.aspect, 0.1)), 1.0 / 720.0) * 1.8;
    float luma = saturate((SpLuma(e.color.rgb) - 0.5) * contr + 0.5);

    float gx = SpLuma(Fetch(saturate(e.uv + float2(px.x, 0.0))).rgb) - SpLuma(Fetch(saturate(e.uv - float2(px.x, 0.0))).rgb);
    float gy = SpLuma(Fetch(saturate(e.uv + float2(0.0, px.y))).rgb) - SpLuma(Fetch(saturate(e.uv - float2(0.0, px.y))).rgb);
    float edge = saturate(length(float2(gx, gy)) * 2.5 * edgeD);

    float tooth = SpFbm(e.uv * float2(e.aspect, 1.0) * 75.0, 3);
    float chalk = saturate((pow(luma, 1.35) * glow + edge * 0.55) * lerp(1.0, 0.65 + 0.7 * tooth, grain));

    float3 paper = saturate(e.values2.rgb + (tooth - 0.5) * 0.07 * grain);
    float3 outRgb = lerp(paper, e.values.rgb, chalk);

    return float4(lerp(e.color.rgb, outRgb, mixAmt), e.color.a);
}
