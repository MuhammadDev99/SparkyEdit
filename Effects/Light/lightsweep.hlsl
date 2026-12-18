// Light Sweep: glossy linear-HDR metallic light bar sweeping across the layer's visible alpha.
// sparky:pointwise
// sparky:frame
//
// values  : x Position (%)  y Auto Speed (%)  z Angle (deg)  w Width (%)
// values2 : x Intensity (%) y Softness (%)
// values3 : rgba Color

float4 Effect(EffectInput e)
{
    float intensity = max(e.values2.x / 100.0, 0.0);
    if (intensity < 0.001 || e.color.a < 0.0001)
        return e.color;

    float pos = e.values.x / 100.0;
    float spd = max(e.values.y / 100.0, 0.0);
    if (spd > 0.001)
        pos = frac(pos + e.time * spd * 0.45) * 2.0 - 0.5;

    float rad  = radians(e.values.z);
    float2 dir = float2(cos(rad), sin(rad));
    float2 p   = SpCentered(e.uv, e.aspect);
    float  d   = abs(dot(p, dir) - (pos - 0.5) * max(e.aspect, 1.0));

    float w    = max(e.values.w / 100.0, 0.01) * 0.5;
    float soft = saturate(e.values2.y / 100.0);

    float core     = exp(-pow(d / max(w * 0.28, 0.003), 2.0));
    float shoulder = smoothstep(w * (1.0 + soft * 1.4), w * 0.1, d);
    float beam     = (core * 0.75 + shoulder * 0.45) * intensity;

    float3 tintLin = SpSrgbToLinear(max(e.values3.rgb, 0.0));
    float3 srcLin  = SpSrgbToLinear(max(e.color.rgb, 0.0));
    float3 litLin  = srcLin + tintLin * beam;

    const float kneeTop = 0.8;
    float3 over = max(litLin - kneeTop, 0.0);
    litLin = min(litLin, kneeTop) + (1.0 - kneeTop) * (1.0 - exp(-over / (1.0 - kneeTop)));

    float3 rgb = SpDither8(SpLinearToSrgb(litLin), SpUvToPixel(e.uv, e.aspect, 1080.0));
    return float4(rgb, e.color.a);
}
