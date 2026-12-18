// Concentric Water Ripples: expanding circular surface waves.
// sparky:frame
float4 Effect(EffectInput e)
{
    float2 center = e.values.xy;
    float amp = (e.values.z / 100.0) * 0.02;
    float freq = e.values.w;
    float spd = e.values2.x / 100.0;
    float2 d = (e.uv - center) * float2(e.aspect, 1.0);
    float r = length(d);
    float w = sin(r * freq - e.time * spd * 6.0) * exp(-r * 2.2);
    float2 dir = (r > 1e-4) ? (d / r) : float2(0.0, 0.0);
    float3 col = Fetch(saturate(e.uv + dir * w * amp)).rgb;
    return float4(saturate(col + max(w, 0.0) * 0.12), e.color.a);
}
