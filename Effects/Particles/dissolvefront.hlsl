// Dissolve Front: a moving line sweeps over the picture and everything behind it is GONE (Invert: everything behind it is there, in front of it gone). Made to be used with a Picture particle emitter: the emitter
// is born ON this very line (both compile the SpFront* functions of SparkyStd.hlsl: same noise, same seed, same direction, same softness), so the picture vanishes exactly where the particles appear.
// Pointwise (it only uses e.color): it fuses into the pass in front of it and costs no pass of its own.
// values : xyzw Edge colour (linear r, g, b + unused)
// values2: x Progress (%)   y Mode (1 sweep, 2 organic sweep, 3 radial)   z Direction (degrees, 0 = moves right, 90 = down)   w Roughness (%, ignored by Mode 1)
// values3: x Scale (noise cells per picture height)   y Seed   z Softness (% of the front's travel)   w Invert (0 / 1)
// values4: x Edge glow (%): a glowing line along the front itself
// sparky:frame

float4 Effect(EffectInput e)
{
    float progress = saturate(e.values2.x / 100.0);
    int   mode     = clamp((int)(e.values2.y + 0.5), 1, 3);
    float angle    = radians(e.values2.z);
    float rough    = mode == 1 ? 0.0 : clamp(e.values2.w / 100.0, 0.0, 0.85);
    float scale    = max(e.values3.x, 0.5);
    float seed     = e.values3.y;
    float soft     = clamp(e.values3.z / 100.0, 0.01, 0.5);
    bool  invert   = e.values3.w > 0.5;

    float gone = SpFrontMask(e.uv, e.aspect, mode, angle, rough, scale, seed, progress, soft);
    float keep = invert ? gone : 1.0 - gone;
    float band = SpFrontBand(e.uv, e.aspect, mode, angle, rough, scale, seed, progress, soft);

    float3 rgb = e.color.rgb + e.values.rgb * band * (e.values4.x / 100.0) * keep;
    return float4(saturate(rgb), e.color.a * keep);
}
