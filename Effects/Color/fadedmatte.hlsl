// Matte Indie Film: lifted milky black point & muted filmic palette.
// sparky:pointwise
float4 Effect(EffectInput e)
{
    float inten = saturate(e.values.x / 100.0);
    float lift = saturate(e.values.y / 100.0) * 0.16;
    float warm = e.values.z / 100.0;
    float3 c = SpSaturation(e.color.rgb, 0.85);
    c = lerp(lift.xxx, float3(0.95, 0.93, 0.90), c);
    c.r = saturate(c.r + warm * 0.08);
    c.b = saturate(c.b - warm * 0.06);
    return float4(lerp(e.color.rgb, c, inten), e.color.a);
}
