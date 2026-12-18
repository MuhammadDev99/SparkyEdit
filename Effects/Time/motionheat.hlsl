// Motion Velocity Heatmap: thermal visualization of temporal pixel speed.
// sparky:time(-2, 2)
float4 Effect(EffectInput e)
{
    if (HasTemporal() < 0.5)
        return e.color;
    float sens = (e.values.x / 100.0) * 3.5;
    float mixA = saturate(e.values.y / 100.0);
    float d = length(e.color.rgb - FetchAt(e.uv, -1).rgb) + length(FetchAt(e.uv, 1).rgb - e.color.rgb);
    float h = saturate(d * sens);
    float3 heat = SpPalette(h * 0.75, float3(0.5, 0.5, 0.5), float3(0.5, 0.5, 0.5), float3(1.0, 1.0, 1.0), float3(0.65, 0.35, 0.15));
    return float4(lerp(e.color.rgb, lerp(e.color.rgb * 0.25, heat, h), mixA), e.color.a);
}
