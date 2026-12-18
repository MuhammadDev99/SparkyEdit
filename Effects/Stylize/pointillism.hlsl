// Pointillism Painting: impressionist stipple dabs on textured canvas.
// values : xyzw Canvas Color
// values2: x Dot Size   y Jitter (%)   z Color Shift (%)   w Saturation (%)
// values3: x Softness (%)   y Mix (%)
// sparky:frame

float4 Effect(EffectInput e)
{
    float scale  = max(e.values2.x, 8.0);
    float jitter = saturate(e.values2.y / 100.0);
    float cShift = saturate(e.values2.z / 100.0);
    float sat    = e.values2.w / 100.0;
    float soft   = saturate(e.values3.x / 100.0) * 0.35 + 0.03;
    float mixAmt = saturate(e.values3.y / 100.0);

    float2 p    = float2(e.uv.x * e.aspect, e.uv.y) * scale;
    float2 cell = floor(p);
    float2 f    = frac(p) - 0.5;

    float2 rnd  = SpHash22(cell) - 0.5;
    float2 dabCenter = rnd * 0.45 * jitter;
    float  d    = length(f - dabCenter);
    float  dabMask = 1.0 - smoothstep(0.46 - soft, 0.48, d);

    float2 sampleUv = saturate(float2((cell + 0.5 + dabCenter) / float2(scale * max(e.aspect, 0.1), scale)));
    float3 dabCol = SpSaturation(Fetch(sampleUv).rgb, sat);
    float3 varCol = dabCol + (SpHash33(float3(cell, 1.0)) - 0.5) * 0.22 * cShift;

    float3 outRgb = lerp(e.values.rgb, saturate(varCol), dabMask);
    return float4(lerp(e.color.rgb, outRgb, mixAmt), e.color.a);
}
