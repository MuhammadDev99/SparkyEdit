// Warm Candle Flicker: organic flickering firelight glow.
// sparky:frame
// sparky:pointwise
float4 Effect(EffectInput e)
{
    float2 orig = e.values.xy;
    float inten = e.values.z / 100.0;
    float flick = saturate(e.values.w / 100.0);
    float rad = max(e.values2.x / 100.0, 0.1);
    float warm = saturate(e.values2.y / 100.0);

    float pulse = 1.0 + (SpPerlin(float2(e.time * 7.5, 1.7)) * 0.25 + sin(e.time * 19.0) * 0.08) * flick;
    float d = length((e.uv - orig) * float2(e.aspect, 1.0));
    float falloff = exp(-d / (0.45 * rad)) * pulse;
    float3 fire = lerp(float3(1.0, 0.85, 0.65), float3(1.0, 0.48, 0.12), warm);

    float3 rgb = SpBlendScreen(e.color.rgb, saturate(fire * falloff * inten * 0.65 * e.color.a));
    return float4(rgb, e.color.a);
}
