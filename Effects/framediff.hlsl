// sparky:time(-2, 2)
// Temporal motion delta highlighter
float4 Effect(EffectInput e)
{
    float gain     = e.Param(0, 220.0) * 0.01;
    float keepBg   = e.Param(1, 25.0) * 0.01;
    float3 motCol  = e.ParamColor(4, float3(0.25, 0.85, 1.0)).rgb;

    float4 cur  = e.Sample(e.uv);
    float3 prev = e.SampleFrame(-2, e.uv).rgb;
    float3 next = e.SampleFrame(2, e.uv).rgb;

    float diff = length(cur.rgb - prev) + length(next - cur.rgb);
    float motion = saturate(diff * gain);

    float3 col = cur.rgb * keepBg + motCol * motion * 1.4;
    return float4(lerp(cur.rgb, saturate(col), e.master), cur.a);
}
