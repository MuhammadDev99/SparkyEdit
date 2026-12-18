// Arcade Phosphor Mask: macro RGB subpixel triads & scanlines.
// values : x Cell Scale (px)   y Mask Strength (%)   z Scanlines (%)   w Bloom Boost (%)
// values2: x Stagger (0/1)     y Mix (%)
// sparky:frame

float4 Effect(EffectInput e)
{
    float scale   = max(e.values.x, 1.5);
    float maskStr = saturate(e.values.y / 100.0);
    float scanStr = saturate(e.values.z / 100.0);
    float boost   = e.values.w / 100.0;
    float stagger = (e.values2.x > 0.5) ? 0.5 : 0.0;
    float mixAmt  = saturate(e.values2.y / 100.0);

    float2 px = SpUvToPixel(e.uv, e.aspect, 1080.0) / scale;
    float  row = floor(px.y);
    float  xCoord = px.x + frac(row * 0.5) * stagger * 3.0;
    int    sub = (int)floor(SpMod(xCoord, 3.0));

    float3 triad = (sub == 0) ? float3(1.0, 0.15, 0.15) :
                   (sub == 1) ? float3(0.15, 1.0, 0.15) :
                                float3(0.15, 0.15, 1.0);

    float2 cellUv = saturate((floor(px) + 0.5) * scale / float2(1080.0 * max(e.aspect, 0.1), 1080.0));
    float3 src = Fetch(cellUv).rgb;

    float scanGap = lerp(1.0, 0.35 + 0.65 * sin(frac(px.y) * 3.14159265), scanStr);
    float3 masked = src * lerp(float3(1.0, 1.0, 1.0), triad * boost, maskStr) * scanGap;

    return float4(lerp(e.color.rgb, saturate(masked), mixAmt), e.color.a);
}
