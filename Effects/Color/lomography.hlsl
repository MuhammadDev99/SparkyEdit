// Lomo Toy Camera: punchy toy-camera cross tint + heavy vignette.
// sparky:frame
float4 Effect(EffectInput e)
{
    float inten = saturate(e.values.x / 100.0);
    float vig = saturate(e.values.y / 100.0);
    float sat = e.values.z / 100.0;
    float3 c = SpSaturation(e.color.rgb, sat);
    c = saturate((c - 0.5) * 1.25 + 0.5);
    c *= float3(1.04, 1.02, 0.94);
    c *= SpVignette(e.uv, e.aspect, vig * 0.85, 0.55);
    return float4(lerp(e.color.rgb, saturate(c), inten), e.color.a);
}
