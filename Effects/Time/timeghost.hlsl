// Negative Motion Ghost: inverted complementary temporal ghost.
// sparky:time(-6, 0)
float4 Effect(EffectInput e)
{
    if (HasTemporal() < 0.5)
        return e.color;
    int off = clamp((int)(e.values.x + 0.5), 1, 6);
    float inten = saturate(e.values.y / 100.0);
    float3 past = 1.0 - FetchAt(e.uv, -off).rgb;
    return float4(lerp(e.color.rgb, past, inten * 0.5), e.color.a);
}
