// Radial Edge Softener: blurs only outer frame edges.
// sparky:frame
float4 Effect(EffectInput e)
{
    float blurA = (e.values.x / 100.0) * 0.014;
    float rad = e.values.y / 100.0;
    float soft = max(e.values.z / 100.0, 0.04);
    float mixA = saturate(e.values.w / 100.0);

    float d = length(e.uv - 0.5) * 1.414;
    float mask = smoothstep(rad - soft * 0.5, rad + soft * 0.5, d);

    float3 sum = float3(0.0, 0.0, 0.0);
    [unroll] for (int y = -1; y <= 1; y++)
    {
        [unroll] for (int x = -1; x <= 1; x++)
        {
            sum += Fetch(saturate(e.uv + float2((float)x, (float)y) * blurA * mask)).rgb;
        }
    }
    return float4(lerp(e.color.rgb, sum / 9.0, mixA), e.color.a);
}
