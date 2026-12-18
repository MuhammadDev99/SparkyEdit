// Slow-Shutter Cinema Drag: 8-frame temporal shutter average.
// sparky:time(-8, 0)
float4 Effect(EffectInput e)
{
    if (HasTemporal() < 0.5)
        return e.color;
    int n = clamp((int)(e.values.x + 0.5), 2, 8);
    float mixA = saturate(e.values.y / 100.0);
    float3 sum = e.color.rgb;
    float cnt = 1.0;
    [unroll] for (int i = 1; i <= 8; i++)
    {
        if (i < n)
        {
            sum += FetchAt(e.uv, -i).rgb;
            cnt += 1.0;
        }
    }
    return float4(lerp(e.color.rgb, sum / cnt, mixA), e.color.a);
}
