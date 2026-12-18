// Topographic Contour Map: cartographic elevation contours & hillshade relief.
// values : xyzw Line Color
// values2: x Style (0..3)   y Levels   z Line Width (%)   w Relief (%)
// values3: x Mix (%)
// sparky:frame

float4 Effect(EffectInput e)
{
    int   style  = clamp((int)(e.values2.x + 0.5), 0, 3);
    float levels = max(floor(e.values2.y + 0.5), 2.0);
    float lWidth = lerp(0.02, 0.18, saturate(e.values2.z / 100.0));
    float relief = saturate(e.values2.w / 100.0);
    float mixAmt = saturate(e.values3.x / 100.0);

    float2 px = float2(1.0 / (1280.0 * max(e.aspect, 0.1)), 1.0 / 720.0) * 2.0;
    float hC = SpLuma(e.color.rgb);
    float hR = SpLuma(Fetch(saturate(e.uv + float2(px.x, 0.0))).rgb);
    float hD = SpLuma(Fetch(saturate(e.uv + float2(0.0, px.y))).rgb);

    float3 n = normalize(float3((hC - hR) * 4.0, (hC - hD) * 4.0, 0.35));
    float shade = lerp(1.0, 0.65 + 0.55 * saturate(dot(n, normalize(float3(-0.6, -0.6, 0.5)))), relief);

    float v = hC * levels;
    float f = abs(frac(v) - 0.5);
    float fw = max(fwidth(v), 0.04);
    float lineMask = 1.0 - smoothstep(lWidth, lWidth + fw * 1.4, f);

    float3 bg = float3(0.0, 0.0, 0.0);
    float3 lineC = e.values.rgb;

    if (style == 0)
    {
        bg = float3(0.92, 0.87, 0.76) * shade;
        lineC = float3(0.28, 0.20, 0.14);
    }
    else if (style == 1)
    {
        bg = float3(0.04, 0.07, 0.10) * shade;
    }
    else if (style == 2)
    {
        bg = lerp(float3(0.04, 0.15, 0.32), float3(0.18, 0.65, 0.72), hC) * shade;
        lineC = float3(0.85, 0.96, 1.0);
    }
    else
    {
        bg = e.color.rgb * shade;
    }

    float3 outRgb = lerp(bg, lineC, lineMask);
    return float4(lerp(e.color.rgb, saturate(outRgb), mixAmt), e.color.a);
}
