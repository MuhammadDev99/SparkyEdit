// sparky:time(-4, 0)
// Temporal cadence stutter step
float4 Effect(EffectInput e)
{
    float holdFrames = clamp(floor(e.Param(0, 3.0)), 1.0, 4.0);
    float blendPrev  = e.Param(1, 20.0) * 0.01;

    float4 cur = e.Sample(e.uv);
    int fIdx = int(floor(e.frame + 0.5));
    int stepN = int(holdFrames);
    int offset = -(fIdx % stepN);

    float3 held = e.SampleFrame(offset, e.uv).rgb;
    float3 col = lerp(held, cur.rgb, blendPrev);

    return float4(lerp(cur.rgb, saturate(col), e.master), cur.a);
}
