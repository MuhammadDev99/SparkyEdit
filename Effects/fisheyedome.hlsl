// sparky:linear
// Spherical dome fisheye lens distortion
float4 Effect(EffectInput e)
{
    float strength = e.Param(0, 55.0) * 0.01;
    float zoom     = e.Param(1, 1.05);
    float vignette = e.Param(2, 30.0) * 0.01;

    float4 src = e.Sample(e.uv);
    float2 p = (e.uv - 0.5) * 2.0 / max(zoom, 0.3);
    float r = length(p);
    float k = 1.0 + strength * r * r;
    float2 warped = (p * k) * 0.5 + 0.5;

    float inBounds = step(0.0, warped.x) * step(warped.x, 1.0) * step(0.0, warped.y) * step(warped.y, 1.0);
    float3 col = e.Sample(saturate(warped)).rgb * inBounds;
    col *= 1.0 - smoothstep(0.65, 1.35, r) * vignette;

    return float4(lerp(src.rgb, col, e.master), src.a);
}
