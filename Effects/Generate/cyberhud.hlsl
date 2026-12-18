// Cyberpunk HUD Visor: rotating targeting rings, corner brackets, telemetry bars.
// values : xyzw HUD Color
// values2: xy Centre (0..1)   z Scale (%)   w Intensity (%)
// values3: x Speed (%)   y Brackets (%)   z Visor Tint (%)
// sparky:frame
// sparky:pointwise

float4 Effect(EffectInput e)
{
    float2 center = e.values2.xy;
    float  scale  = max(e.values2.z / 100.0, 0.2);
    float  inten  = e.values2.w / 100.0;
    float  spd    = e.values3.x / 100.0;
    float  brack  = saturate(e.values3.y / 100.0);
    float  vTint  = saturate(e.values3.z / 100.0);

    float2 p = (e.uv - center) * float2(e.aspect, 1.0) / scale;
    float  r = length(p);
    float  ang = atan2(p.y, p.x);
    float  t = e.time * spd;

    // Rotating segmented targeting rings
    float ring1 = (1.0 - smoothstep(0.002, 0.006, abs(r - 0.22))) * step(0.25, sin(ang * 4.0 + t * 1.4));
    float ring2 = (1.0 - smoothstep(0.0015, 0.005, abs(r - 0.30))) * step(0.0, sin(ang * 12.0 - t * 2.0));
    float crossHair = (1.0 - smoothstep(0.0015, 0.004, min(abs(p.x), abs(p.y)))) * step(0.04, r) * (1.0 - step(0.11, r));

    // Corner framing brackets
    float2 sp = abs(SpCentered(e.uv, e.aspect));
    float  bx = 1.0 - smoothstep(0.002, 0.006, abs(sp.x - 0.42 * e.aspect));
    float  by = 1.0 - smoothstep(0.002, 0.006, abs(sp.y - 0.42));
    float  cornerZone = step(0.32 * e.aspect, sp.x) * step(0.32, sp.y);
    float  cornerB = max(bx, by) * cornerZone * brack;

    float  hud = saturate(ring1 + ring2 * 0.8 + crossHair + cornerB);
    float3 base = lerp(e.color.rgb, e.color.rgb * (0.65 + 0.5 * e.values.rgb), vTint);
    float3 rgb  = SpBlendScreen(base, saturate(e.values.rgb * hud * inten * e.color.a));

    return float4(rgb, e.color.a);
}
