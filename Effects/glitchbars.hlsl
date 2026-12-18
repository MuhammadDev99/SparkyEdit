// sparky:frame
// Digital block glitch bars with RGB split
float HashBar(float2 p)
{
    p = frac(p * float2(234.12, 567.89));
    p += dot(p, p + 19.3);
    return frac(p.x * p.y);
}

float4 Effect(EffectInput e)
{
    float amount = e.Param(0, 55.0) * 0.01;
    float blocks = e.Param(1, 18.0);
    float rate   = e.Param(2, 8.0);

    float4 src = e.Sample(e.uv);
    float tStep = floor(e.time * rate);
    float row = floor(e.uv.y * blocks);
    float rnd = HashBar(float2(row, tStep));

    float active = step(1.0 - amount * 0.45, rnd);
    float shift = (HashBar(float2(row + 5.0, tStep)) - 0.5) * 0.14 * active;

    float r = e.Sample(float2(frac(e.uv.x + shift * 1.3), e.uv.y)).r;
    float g = e.Sample(float2(frac(e.uv.x + shift), e.uv.y)).g;
    float b = e.Sample(float2(frac(e.uv.x + shift * 0.7), e.uv.y)).b;

    return float4(lerp(src.rgb, float3(r, g, b), e.master), src.a);
}
