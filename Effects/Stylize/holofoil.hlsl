// Holographic Foil Sticker: micro-prismatic diffraction grating + star-flake sparkles.
// values : x Intensity (%)   y Grating Scale   z Sweep Speed (%)   w Sparkles (%)
// values2: x Rainbow Shift (%)   y Angle (deg)
// sparky:frame

float4 Effect(EffectInput e)
{
    float inten  = saturate(e.values.x / 100.0);
    float scale  = max(e.values.y, 4.0);
    float spd    = e.values.z / 100.0;
    float spark  = e.values.w / 100.0;
    float rShift = e.values2.x / 100.0;
    float ang    = radians(e.values2.y);

    float2 p = SpRotate(SpCentered(e.uv, e.aspect), ang);
    float  t = e.time * spd * 0.8;
    float  luma = SpLuma(e.color.rgb);

    float  grating = sin(p.x * scale * 4.0 + luma * 6.0 - t * 2.5) * 0.5 + 0.5;
    float  phase = p.x * 1.4 + p.y * 0.8 + luma * 0.7 + rShift + t * 0.45;
    float3 prism = SpPalette(phase, float3(0.5, 0.5, 0.5), float3(0.5, 0.5, 0.5), float3(1.0, 1.0, 1.0), float3(0.0, 0.33, 0.67));

    // Glittery foil flakes
    float2 fp = float2(e.uv.x * e.aspect, e.uv.y) * (scale * 1.4);
    float2 fid = floor(fp);
    float  fh  = SpHash12(fid);
    float  glint = pow(0.5 + 0.5 * sin(fh * 30.0 + t * 4.5), 10.0) * step(0.75, fh) * spark;

    float3 foil = e.color.rgb + prism * (0.25 + 0.65 * grating) * (0.35 + 0.85 * luma) * inten + glint * 0.75;
    return float4(saturate(foil), e.color.a);
}
