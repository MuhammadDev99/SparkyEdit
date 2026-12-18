// Double Vortex Pinch: dual counter-rotating spiral eddies.
// sparky:frame
float4 Effect(EffectInput e)
{
    float str = (e.values.x / 100.0) * 3.5;
    float sep = (e.values.y / 100.0) * 0.5;
    float mixA = saturate(e.values.z / 100.0);
    float2 p = SpCentered(e.uv, e.aspect);
    float2 c1 = float2(-sep, 0.0);
    float2 c2 = float2( sep, 0.0);
    float a1 = exp(-length(p - c1) * 4.5) * str;
    float a2 = -exp(-length(p - c2) * 4.5) * str;
    float2 tp = SpRotate(p - c1, a1) + c1;
    tp = SpRotate(tp - c2, a2) + c2;
    return float4(lerp(e.color.rgb, Fetch(saturate(SpUncentered(tp, e.aspect))).rgb, mixA), e.color.a);
}
