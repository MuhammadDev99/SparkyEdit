// Spider-Verse Pop Print: halftone dots + shadow crosshatch + CMYK offset + ink edges.
// values : x Dot Scale   y Hatch Strength (%)   z CMYK Split (%)   w Outline (%)
// values2: x Saturation (%)   y Mix (%)
// sparky:frame

float4 Effect(EffectInput e)
{
    float dScale = max(e.values.x, 8.0);
    float hatchS = saturate(e.values.y / 100.0);
    float split  = (e.values.z / 100.0) * 0.006;
    float outStr = e.values.w / 100.0;
    float sat    = e.values2.x / 100.0;
    float mixAmt = saturate(e.values2.y / 100.0);

    float cR = Fetch(saturate(e.uv + float2( split, -split * 0.5))).r;
    float cG = Fetch(e.uv).g;
    float cB = Fetch(saturate(e.uv - float2( split,  split * 0.5))).b;
    float3 col = SpSaturation(float3(cR, cG, cB), sat);
    float  luma = SpLuma(col);

    // Highlight halftone dots
    float2 dp = SpRotate(SpCentered(e.uv, e.aspect), 0.52) * dScale;
    float  dotR = luma * 0.48;
    float  dotM = 1.0 - smoothstep(dotR - 0.07, dotR + 0.07, length(frac(dp) - 0.5));
    col = lerp(col, col * 1.25 + 0.12, dotM * smoothstep(0.45, 0.85, luma) * 0.55);

    // Shadow diagonal ink hatching
    float2 hp = SpRotate(SpCentered(e.uv, e.aspect), -0.78) * (dScale * 2.2);
    float  hatch = smoothstep(0.35, 0.75, sin(hp.x * 6.28318) * 0.5 + 0.5);
    float  shMask = (1.0 - smoothstep(0.12, 0.45, luma)) * hatchS;
    col *= (1.0 - hatch * shMask * 0.65);

    // Bold comic ink edge
    float2 px = float2(1.0 / (1280.0 * max(e.aspect, 0.1)), 1.0 / 720.0) * 1.8;
    float gx = SpLuma(Fetch(saturate(e.uv + float2(px.x, 0.0))).rgb) - SpLuma(Fetch(saturate(e.uv - float2(px.x, 0.0))).rgb);
    float gy = SpLuma(Fetch(saturate(e.uv + float2(0.0, px.y))).rgb) - SpLuma(Fetch(saturate(e.uv - float2(0.0, px.y))).rgb);
    float edge = smoothstep(0.16, 0.42, length(float2(gx, gy)) * 2.2 * outStr);
    col = lerp(col, float3(0.04, 0.04, 0.06), edge);

    return float4(lerp(e.color.rgb, saturate(col), mixAmt), e.color.a);
}
