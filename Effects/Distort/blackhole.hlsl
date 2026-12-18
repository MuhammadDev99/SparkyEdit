// Black Hole Gravitational Lens: Einstein ring bending + accretion halo.
// values : xyzw Halo Color
// values2: xy Centre (0..1)   z Mass (%)   w Horizon (%)
// values3: x Halo Glow (%)    y Spin (%)   z Chroma (%)
// sparky:frame

float4 Effect(EffectInput e)
{
    float2 center  = e.values2.xy;
    float  mass    = (e.values2.z / 100.0) * 0.14;
    float  horizon = max(e.values2.w / 100.0, 0.02);
    float  glow    = e.values3.x / 100.0;
    float  spin    = e.values3.y / 100.0;
    float  chroma  = saturate(e.values3.z / 100.0) * 0.015;

    float2 p = (e.uv - center) * float2(e.aspect, 1.0);
    float  r = max(length(p), 1e-4);
    float2 dir = p / r;

    // Gravitational deflection bends outer rays inward
    float deflect = mass / max(r - horizon * 0.65, 0.025);
    float2 lensedP = p - dir * deflect;
    float2 sampleUv = center + lensedP * float2(1.0 / max(e.aspect, 0.1), 1.0);

    float3 col = float3(
        Fetch(saturate(sampleUv + dir * chroma * deflect)).r,
        Fetch(saturate(sampleUv)).g,
        Fetch(saturate(sampleUv - dir * chroma * deflect)).b
    );

    // Dark event horizon
    float inside = smoothstep(horizon * 0.85, horizon * 1.08, r);
    col *= inside;

    // Swirling accretion photon ring
    float ang = atan2(p.y, p.x);
    float swirl = 0.65 + 0.35 * SpPerlin(float2(ang * 3.0 - e.time * spin * 2.5, r * 18.0));
    float ring  = exp(-pow((r - horizon * 1.12) / (horizon * 0.35), 2.0)) * swirl;
    col = saturate(col + e.values.rgb * ring * glow * 1.4);

    return float4(col, e.color.a);
}
