// Pocket Camera Dither: 1998 handheld 4-shade ordered dither.
// sparky:frame
float4 Effect(EffectInput e)
{
    float dither = saturate(e.values.x / 100.0);
    float contr = e.values.y / 100.0;
    float mixA = saturate(e.values.z / 100.0);

    float2 res = float2(128.0 * max(e.aspect, 0.1), 112.0);
    float2 cell = floor(e.uv * res);
    float luma = saturate((SpLuma(Fetch(saturate((cell + 0.5) / res)).rgb) - 0.5) * contr + 0.5);
    float b = (SpIgn(cell) - 0.5) * 0.45 * dither;
    float q = clamp(floor((luma + b) * 4.0), 0.0, 3.0);
    float3 col = (q < 0.5) ? float3(0.06, 0.22, 0.06) :
                 (q < 1.5) ? float3(0.19, 0.38, 0.19) :
                 (q < 2.5) ? float3(0.55, 0.67, 0.06) : float3(0.75, 0.85, 0.22);
    return float4(lerp(e.color.rgb, col, mixA), e.color.a);
}
