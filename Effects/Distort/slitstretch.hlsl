// Elastic Slit Stretch: stretches one slice across the frame.
// sparky:frame
float4 Effect(EffectInput e)
{
    float pos = e.values.x / 100.0;
    float vert = e.values.y;
    float mixA = saturate(e.values.z / 100.0);
    float2 uv = (vert > 0.5) ? float2(e.uv.x, pos) : float2(pos, e.uv.y);
    return float4(lerp(e.color.rgb, Fetch(saturate(uv)).rgb, mixA), e.color.a);
}
