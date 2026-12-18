// Tactical Radar Sweep: concentric rings, crosshairs, rotating beam, target blips.
// values : xyzw Radar Color
// values2: xy Centre (0..1)   z Speed (%)   w Intensity (%)
// values3: x Rings   y Blips (%)   z Background (%)
// sparky:frame
// sparky:pointwise

float4 Effect(EffectInput e)
{
    float2 center = e.values2.xy;
    float  spd    = e.values2.z / 100.0;
    float  inten  = e.values2.w / 100.0;
    float  rings  = max(floor(e.values3.x + 0.5), 1.0);
    float  blips  = saturate(e.values3.y / 100.0);
    float  bgAmt  = saturate(e.values3.z / 100.0);

    float2 p = (e.uv - center) * float2(e.aspect, 1.0);
    float  r = length(p);
    float  ang = atan2(p.y, p.x);

    float  scope = 1.0 - smoothstep(0.44, 0.45, r);
    float  ringL = (1.0 - smoothstep(0.015, 0.04, abs(frac(r * rings / 0.44) - 0.5) * 2.0)) * scope * 0.45;
    float  cross = (1.0 - smoothstep(0.0015, 0.004, min(abs(p.x), abs(p.y)))) * scope * 0.35;

    float  beamAng = SpMod(e.time * spd * 1.8, 6.2831853);
    float  da = SpMod(beamAng - (ang + 3.14159265), 6.2831853);
    float  sweep = exp(-da * 2.4) * scope * 0.65;
    float  lead  = (1.0 - smoothstep(0.0, 0.04, da)) * scope * 0.9;

    // Pulsing target blips illuminated by the sweep
    float2 bp = p * 7.5;
    float  bh = SpHash12(floor(bp));
    float  bd = length(frac(bp) - 0.5);
    float  blip = step(0.88, bh) * (1.0 - smoothstep(0.06, 0.16, bd)) * exp(-da * 1.2) * blips * scope;

    float3 radar = e.values.rgb * (ringL + cross + sweep + lead + blip * 1.6) * inten;
    float3 rgb = SpBlendScreen(e.color.rgb * bgAmt, saturate(radar * e.color.a));
    return float4(rgb, e.color.a);
}
