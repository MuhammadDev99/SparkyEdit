// sparky:frame
// Rising thermal heat mirage shimmer
float4 Effect(EffectInput e)
{
    float heat  = e.Param(0, 18.0) * 0.001;
    float speed = e.Param(1, 4.0);
    float scale = e.Param(2, 24.0);

    float4 src = e.Sample(e.uv);
    float rise = e.uv.y * scale + e.time * speed;
    float n1 = sin(rise + sin(e.uv.x * scale * 0.7) * 2.0);
    float n2 = cos(rise * 1.3 - e.uv.x * scale * 0.9);

    float mask = smoothstep(0.15, 0.95, e.uv.y);
    float2 uv = saturate(e.uv + float2(n1, n2 * 0.5) * heat * mask);

    float3 col = e.Sample(uv).rgb;
    return float4(lerp(src.rgb, col, e.master), src.a);
}
