// Soft Pastel Drawing: velvety directional pastel chalk strokes on toothy paper.
// sparky:frame
float4 Effect(EffectInput e)
{
    float strk = (e.values.x / 100.0) * 0.008;
    float grain = saturate(e.values.y / 100.0);
    float sat = e.values.z / 100.0;
    float mixA = saturate(e.values.w / 100.0);

    float2 p = float2(e.uv.x * e.aspect, e.uv.y);
    float2 dir = SpCurl(p * 6.0, 0.0) * strk;
    float3 col = (
        Fetch(saturate(e.uv - dir)).rgb +
        e.color.rgb +
        Fetch(saturate(e.uv + dir)).rgb
    ) / 3.0;
    col = SpSaturation(col, sat);
    float tooth = (SpFbm(p * 65.0, 3) - 0.5) * 0.16 * grain;
    col = saturate(col + tooth + 0.04 * grain);
    return float4(lerp(e.color.rgb, col, mixA), e.color.a);
}
