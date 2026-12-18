// Expanding Beat Rings: concentric neon shock-rings + radial wave kick.
// values : xyzw Ring Color
// values2: xy Centre (0..1)   z Frequency   w Speed (%)
// values3: x Intensity (%)    y Wave Kick (%)   z Thickness (%)
// sparky:frame

float4 Effect(EffectInput e)
{
    float2 center = e.values2.xy;
    float  freq   = max(e.values2.z, 1.0);
    float  spd    = e.values2.w / 100.0;
    float  inten  = e.values3.x / 100.0;
    float  kick   = (e.values3.y / 100.0) * 0.015;
    float  thick  = lerp(0.02, 0.22, saturate(e.values3.z / 100.0));

    float2 p = (e.uv - center) * float2(e.aspect, 1.0);
    float  r = length(p);
    float  phase = frac(r * freq - e.time * spd * 0.85);
    float  ringD = min(phase, 1.0 - phase);
    float  ring  = exp(-pow(ringD / thick, 2.0)) * smoothstep(0.02, 0.12, r);

    float2 dir = (r > 1e-4) ? (p / r) : float2(0.0, 0.0);
    float3 src = Fetch(saturate(e.uv + dir * ring * kick)).rgb;

    float3 glow = lerp(e.values.rgb, float3(1.0, 1.0, 1.0), ring * 0.4) * ring * inten;
    float3 rgb  = SpBlendScreen(src, saturate(glow * e.color.a));
    return float4(rgb, e.color.a);
}
