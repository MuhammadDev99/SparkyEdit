// Flicker: deterministic linear-light exposure flicker / beat strobe.
// sparky:pointwise
//
// values  : x Intensity (%)  y Speed (Hz)  z Sharpness (%)  w Flash Bright (%)
// values2 : x Seed

float4 Effect(EffectInput e)
{
    float amt = saturate(e.values.x / 100.0);
    if (amt < 0.001)
        return e.color;

    float spd   = max(e.values.y, 0.1);
    float sharp = saturate(e.values.z / 100.0);
    float bias  = saturate(e.values.w / 100.0);
    float seed  = e.values2.x * 1.37;

    float ph = e.time * spd + seed;
    float i0 = floor(ph);
    float f  = frac(ph);

    float r0 = SpHash11(i0 + seed);
    float r1 = SpHash11(i0 + 1.0 + seed);
    float smoothWave = lerp(r0, r1, f * f * (3.0 - 2.0 * f));
    float hardWave   = step(0.5, f);
    float wave       = lerp(smoothWave, hardWave, sharp);

    float centered = (wave - (1.0 - bias)) * 2.0;
    float stops    = centered * amt * 1.6;
    float gain     = exp2(stops);

    float3 lin = SpSrgbToLinear(max(e.color.rgb, 0.0)) * gain;
    const float kneeTop = 0.82;
    float3 over = max(lin - kneeTop, 0.0);
    lin = min(lin, kneeTop) + (1.0 - kneeTop) * (1.0 - exp(-over / (1.0 - kneeTop)));

    return float4(SpLinearToSrgb(max(lin, 0.0)), e.color.a);
}
