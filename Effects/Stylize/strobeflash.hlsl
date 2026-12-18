// Club Strobe & Invert: rhythmic strobe & invert hits.
// sparky:frame
// sparky:pointwise
float4 Effect(EffectInput e)
{
    float rate = e.values.x;
    float inten = saturate(e.values.y / 100.0);
    float inv = e.values.z;
    float hit = pow(1.0 - frac(e.time * rate), 4.0) * inten;
    float3 col = (inv > 0.5) ? lerp(e.color.rgb, 1.0 - e.color.rgb, step(0.5, hit)) : saturate(e.color.rgb + hit);
    return float4(col, e.color.a);
}
