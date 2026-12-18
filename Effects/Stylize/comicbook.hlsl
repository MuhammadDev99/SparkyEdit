// Comic Book Pop-Art: quantized colors, angled Ben-Day dots, and ink outlines.
// values : xyzw Ink Color
// values2: x Color Levels   y Dot Scale   z Dot Strength (%)   w Outline (%)
// values3: x Saturation (%)   y Mix (%)
// sparky:frame

float4 Effect(EffectInput e)
{
    float levels = max(floor(e.values2.x + 0.5), 2.0);
    float dScale = max(e.values2.y, 8.0);
    float dStr   = saturate(e.values2.z / 100.0);
    float outStr = e.values2.w / 100.0;
    float sat    = e.values3.x / 100.0;
    float mixAmt = saturate(e.values3.y / 100.0);

    float2 px = float2(1.0 / (1280.0 * max(e.aspect, 0.1)), 1.0 / 720.0) * 1.6;
    float3 src = SpSaturation(e.color.rgb, sat);
    float3 quant = floor(src * levels + 0.5) / levels;

    // Angled Ben-Day dot screen in midtones/shadows
    float2 dp = SpRotate(SpCentered(e.uv, e.aspect), 0.52) * dScale;
    float2 cell = frac(dp) - 0.5;
    float luma = SpLuma(src);
    float dotRad = (1.0 - luma) * 0.52;
    float dotMask = (1.0 - smoothstep(dotRad - 0.08, dotRad + 0.08, length(cell))) * dStr * (1.0 - smoothstep(0.65, 0.92, luma));

    float3 comic = lerp(quant, e.values.rgb, dotMask * 0.55);

    // Bold Sobel ink outline
    float gx = SpLuma(Fetch(saturate(e.uv + float2(px.x, 0.0))).rgb) - SpLuma(Fetch(saturate(e.uv - float2(px.x, 0.0))).rgb);
    float gy = SpLuma(Fetch(saturate(e.uv + float2(0.0, px.y))).rgb) - SpLuma(Fetch(saturate(e.uv - float2(0.0, px.y))).rgb);
    float edge = smoothstep(0.18, 0.45, length(float2(gx, gy)) * 2.2 * outStr);
    comic = lerp(comic, e.values.rgb, edge);

    return float4(lerp(e.color.rgb, saturate(comic), mixAmt), e.color.a);
}
