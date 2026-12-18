// sparky:linear
// 4-point diffraction star glints on specular highlights
float4 Effect(EffectInput e)
{
    float thresh    = e.Param(0, 72.0) * 0.01;
    float intensity = e.Param(1, 110.0) * 0.01;
    float reach     = e.Param(2, 14.0);
    float angleDeg  = e.Param(3, 45.0);
    float3 tint     = e.ParamColor(4, float3(0.85, 0.92, 1.0)).rgb;

    float4 src = e.Sample(e.uv);
    float rad = radians(angleDeg);
    float2 d1 = float2(cos(rad), sin(rad)) * e.texelSize * reach * 0.18;
    float2 d2 = float2(-d1.y, d1.x);

    float3 spike = float3(0.0, 0.0, 0.0);
    [unroll]
    for (int i = -4; i <= 4; i++)
    {
        if (i == 0) continue;
        float w = 1.0 - abs(float(i)) * 0.18;
        float3 s1 = e.Sample(e.uv + d1 * float(i)).rgb;
        float3 s2 = e.Sample(e.uv + d2 * float(i)).rgb;
        float l1 = dot(s1, float3(0.299, 0.587, 0.114));
        float l2 = dot(s2, float3(0.299, 0.587, 0.114));
        spike += s1 * smoothstep(thresh, 1.0, l1) * w;
        spike += s2 * smoothstep(thresh, 1.0, l2) * w;
    }
    spike *= (0.12 * intensity * tint);

    float3 col = src.rgb + spike;
    return float4(lerp(src.rgb, saturate(col), e.master), src.a);
}
