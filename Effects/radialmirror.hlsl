// sparky:linear
// 4-way quadrant mirror symmetry
float4 Effect(EffectInput e)
{
    float2 center = e.ParamPoint(0, float2(0.5, 0.5));
    float mode    = e.Param(2, 0.0);

    float4 src = e.Sample(e.uv);
    float2 uv = e.uv;
    if (mode < 0.5)
    {
        uv = abs(e.uv - center) + center;
    }
    else if (mode < 1.5)
    {
        uv.x = abs(e.uv.x - center.x) + center.x;
    }
    else
    {
        uv.y = abs(e.uv.y - center.y) + center.y;
    }

    float3 col = e.Sample(saturate(uv)).rgb;
    return float4(lerp(src.rgb, col, e.master), src.a);
}
