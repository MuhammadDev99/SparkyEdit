// Split Diopter Lens: dual focus/zoom split seam.
// sparky:frame
float4 Effect(EffectInput e)
{
    float pos = e.values.x / 100.0;
    float ang = radians(e.values.y);
    float blurA = (e.values.z / 100.0) * 0.012;
    float zoom = max(e.values.w / 100.0, 1.0);
    float soft = max(e.values2.x / 100.0, 0.01);
    float mixA = saturate(e.values2.y / 100.0);

    float2 p = SpRotate(SpCentered(e.uv, e.aspect), ang);
    float split = (pos - 0.5) * e.aspect;
    float side = smoothstep(split - soft, split + soft, p.x);

    float2 zUv = saturate((e.uv - 0.5) / zoom + 0.5);
    float3 sum = float3(0.0, 0.0, 0.0);
    [unroll] for (int i = -2; i <= 2; i++)
    {
        sum += Fetch(saturate(zUv + float2((float)i * blurA, 0.0))).rgb;
        sum += Fetch(saturate(zUv + float2(0.0, (float)i * blurA))).rgb;
    }
    float3 diop = sum / 10.0;
    float3 outRgb = lerp(e.color.rgb, diop, side);
    return float4(lerp(e.color.rgb, outRgb, mixA), e.color.a);
}
