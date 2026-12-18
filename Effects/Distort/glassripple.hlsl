// Wavy Shower Glass: sinusoidal privacy-glass refraction waves.
// sparky:frame
float4 Effect(EffectInput e)
{
    float str = (e.values.x / 100.0) * 0.022;
    float freq = e.values.y;
    float mixA = saturate(e.values.z / 100.0);
    float2 off = float2(sin(e.uv.x * freq), cos(e.uv.y * freq * 0.8)) * str;
    return float4(lerp(e.color.rgb, Fetch(saturate(e.uv + off)).rgb, mixA), e.color.a);
}
