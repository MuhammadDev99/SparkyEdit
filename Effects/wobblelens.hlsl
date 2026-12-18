// sparky:frame
// Elastic jelly lens wobble
float4 Effect(EffectInput e)
{
    float amount = e.Param(0, 30.0) * 0.01;
    float speed  = e.Param(1, 3.0);
    float rings  = e.Param(2, 6.0);

    float4 src = e.Sample(e.uv);
    float2 p = e.uv - 0.5;
    float r = length(p);
    float pulse = 1.0 + sin(r * rings * 3.14159 - e.time * speed) * amount * 0.25;
    float2 uv = saturate(0.5 + p * pulse);

    float3 col = e.Sample(uv).rgb;
    return float4(lerp(src.rgb, col, e.master), src.a);
}
