// Impact Glass Fracture: radial spiderweb + concentric cracks with shard refraction.
// values : xy Impact Point (0..1)   z Spokes   w Rings
// values2: x Refraction (%)   y Crack Bright (%)   z Crack Width (%)   w Spread (%)
// sparky:frame

float4 Effect(EffectInput e)
{
    float2 center = e.values.xy;
    float  spokes = max(floor(e.values.z + 0.5), 3.0);
    float  rings  = max(floor(e.values.w + 0.5), 1.0);
    float  refr   = (e.values2.x / 100.0) * 0.025;
    float  bright = e.values2.y / 100.0;
    float  cWidth = lerp(0.008, 0.06, saturate(e.values2.z / 100.0));
    float  spread = max(e.values2.w / 100.0, 0.1);

    float2 d = (e.uv - center) * float2(e.aspect, 1.0);
    float  r = length(d);
    float  ang = atan2(d.y, d.x) + 3.14159265;

    float  falloff = 1.0 - smoothstep(0.15 * spread, 0.78 * spread, r);

    // Spokes
    float  aScaled = ang * (spokes / 6.2831853);
    float  spokeId = floor(aScaled);
    float  spokeJit = (SpHash11(spokeId * 3.7) - 0.5) * 0.35 + (SpPerlin(float2(r * 10.0, spokeId)) - 0.5) * 0.18;
    float  spokeDist = abs(frac(aScaled + spokeJit) - 0.5) * max(r, 0.05) * 3.5;

    // Concentric rings
    float  rScaled = sqrt(max(r, 1e-4)) * rings * 1.4;
    float  ringId  = floor(rScaled);
    float  ringJit = (SpHash12(float2(spokeId, ringId)) - 0.5) * 0.25;
    float  ringDist = abs(frac(rScaled + ringJit) - 0.5);

    float  crackLine = max(
        1.0 - smoothstep(cWidth * 0.3, cWidth, spokeDist),
        1.0 - smoothstep(cWidth * 0.6, cWidth * 1.8, ringDist) * smoothstep(0.02, 0.08, r)
    ) * falloff;

    float2 shardRnd = SpHash22(float2(spokeId, ringId)) - 0.5;
    float2 sampleUv = saturate(e.uv + shardRnd * refr * falloff);
    float3 col = Fetch(sampleUv).rgb;

    col = saturate(col + crackLine * bright * float3(0.88, 0.95, 1.0));
    return float4(col, e.color.a);
}
