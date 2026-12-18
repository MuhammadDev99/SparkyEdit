// Bi-Color Studio Gels: opposing colored studio light wash.
// sparky:frame
// sparky:pointwise
float4 Effect(EffectInput e)
{
    float inten = e.values3.x / 100.0;
    float ang = radians(e.values3.y);
    float soft = max(e.values3.z / 100.0, 0.1);
    float2 p = SpRotate(SpCentered(e.uv, e.aspect), ang);
    float t = smoothstep(-soft, soft, p.x);
    float3 gel = lerp(e.values.rgb, e.values2.rgb, t);
    float3 rgb = SpBlendScreen(e.color.rgb, saturate(gel * inten * 0.55 * e.color.a));
    return float4(rgb, e.color.a);
}
