// Hyperbolic Lens Pinch: smooth inward pinch warp around a center point.
// sparky:frame
float4 Effect(EffectInput e)
{
    float2 center = e.values.xy;
    float amt = e.values.z / 100.0;
    float rad = max(e.values.w / 100.0, 0.1);
    float2 d = e.uv - center;
    float r = length(d * float2(e.aspect, 1.0));
    float k = saturate(1.0 - r / rad);
    float scale = 1.0 + amt * k * k * 1.4;
    return float4(Fetch(saturate(center + d * scale)).rgb, e.color.a);
}
