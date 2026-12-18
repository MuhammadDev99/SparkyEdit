// sparky:frame
// Counter-rotating RGB channel spin
float4 Effect(EffectInput e)
{
    float spread = e.Param(0, 3.5);
    float speed  = e.Param(1, 1.5);
    float zoom   = e.Param(2, 1.0);

    float4 src = e.Sample(e.uv);
    float2 p = (e.uv - 0.5) / max(zoom, 0.4);
    float aR = radians(spread) * sin(e.time * speed);
    float aB = -aR;

    float2 uvR = float2(p.x * cos(aR) - p.y * sin(aR), p.x * sin(aR) + p.y * cos(aR)) + 0.5;
    float2 uvB = float2(p.x * cos(aB) - p.y * sin(aB), p.x * sin(aB) + p.y * cos(aB)) + 0.5;

    float r = e.Sample(saturate(uvR)).r;
    float g = e.Sample(saturate(p + 0.5)).g;
    float b = e.Sample(saturate(uvB)).b;

    return float4(lerp(src.rgb, float3(r, g, b), e.master), src.a);
}
