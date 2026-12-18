// Exposure: linear-light EV stops + offset + gamma + filmic highlight rolloff.
// sparky:pointwise
//
// values : x Exposure (EV)  y Offset (%)  z Gamma  w Highlight Rolloff (%)

float4 Effect(EffectInput e)
{
    float ev     = e.values.x;
    float offset = e.values.y / 100.0 * 0.25;
    float gamma  = clamp(e.values.z, 0.2, 3.0);
    float roll   = saturate(e.values.w / 100.0);

    float3 lin = SpSrgbToLinear(max(e.color.rgb, 0.0));
    lin = max(lin * exp2(ev) + offset, 0.0);
    lin = pow(lin, (1.0 / gamma).xxx);

    if (roll > 0.001)
    {
        float kneeTop = lerp(0.95, 0.65, roll);
        float3 over   = max(lin - kneeTop, 0.0);
        lin = min(lin, kneeTop) + (1.0 - kneeTop) * (1.0 - exp(-over / max(1.0 - kneeTop, 0.01)));
    }

    float3 rgb = SpDither8(SpLinearToSrgb(max(lin, 0.0)), SpUvToPixel(e.uv, e.aspect, 1080.0));
    return float4(rgb, e.color.a);
}
