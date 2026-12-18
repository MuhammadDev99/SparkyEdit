// sparky:time(-6, 0)
// Temporal trailing frame blur
float4 Effect(EffectInput e)
{
    float trail = e.Param(0, 75.0) * 0.01;
    float decay = e.Param(1, 65.0) * 0.01;

    float4 cur = e.Sample(e.uv);
    float3 acc = cur.rgb;
    float wSum = 1.0;

    [unroll]
    for (int i = 1; i <= 6; i++)
    {
        float w = pow(decay, float(i));
        acc += e.SampleFrame(-i, e.uv).rgb * w;
        wSum += w;
    }

    float3 blended = lerp(cur.rgb, acc / wSum, trail);
    return float4(lerp(cur.rgb, saturate(blended), e.master), cur.a);
}
