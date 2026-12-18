// 3D Cylinder Roll: rotating 3D cylindrical projection.
// sparky:frame
float4 Effect(EffectInput e)
{
    float spd = e.values.x / 100.0;
    float shad = saturate(e.values.y / 100.0);
    float mixA = saturate(e.values.z / 100.0);
    float x = e.uv.x * 2.0 - 1.0;
    float ang = asin(clamp(x, -0.999, 0.999));
    float u = frac(ang / 3.14159265 + 0.5 + e.time * spd * 0.35);
    float shade = lerp(1.0, sqrt(max(1.0 - x * x, 0.0)), shad);
    return float4(lerp(e.color.rgb, Fetch(saturate(float2(u, e.uv.y))).rgb * shade, mixA), e.color.a);
}
