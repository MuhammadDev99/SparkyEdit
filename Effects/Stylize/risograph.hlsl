// Risograph Print: 2-plate spot-ink overprint with misregistration and stochastic grain.
// values : xyzw Ink 1
// values2: xyzw Ink 2
// values3: x Misalign (%)   y Grain (%)   z Contrast (%)   w Paper Texture (%)
// values4: x Ink Density (%)   y Mix (%)
// sparky:frame

float4 Effect(EffectInput e)
{
    float misalign = (e.values3.x / 100.0) * 0.008;
    float grainAmt = saturate(e.values3.y / 100.0);
    float contrast = e.values3.z / 100.0;
    float paperAmt = saturate(e.values3.w / 100.0);
    float density  = e.values4.x / 100.0;
    float mixAmt   = saturate(e.values4.y / 100.0);

    float2 aspectScale = float2(1.0 / max(e.aspect, 0.1), 1.0);
    float2 uv1 = saturate(e.uv + float2( misalign, -misalign * 0.7) * aspectScale);
    float2 uv2 = saturate(e.uv + float2(-misalign * 0.85, misalign * 0.9) * aspectScale);

    float3 c1 = Fetch(uv1).rgb;
    float3 c2 = Fetch(uv2).rgb;

    float l1 = saturate((SpLuma(c1) - 0.5) * contrast + 0.5);
    float l2 = saturate((SpLuma(c2) - 0.5) * contrast + 0.5);

    // Split tonal & chroma separation between the two spot-ink plates
    float plate1 = saturate((1.0 - l1) * 0.85 + max(c1.r - c1.g, 0.0) * 0.65);
    float plate2 = saturate((1.0 - l2) * 0.70 + max(c2.b + c2.g - c2.r * 1.2, 0.0) * 0.75);

    // Stochastic stipple ink grain
    float2 px = SpUvToPixel(e.uv, e.aspect, 1080.0);
    float  g1 = SpIgn(px * 0.85 + float2(11.0, 3.0));
    float  g2 = SpIgn(px * 0.85 + float2(47.0, 29.0));

    float inkMask1 = lerp(plate1, step(g1, plate1 * 1.05), grainAmt * 0.75) * density;
    float inkMask2 = lerp(plate2, step(g2, plate2 * 1.05), grainAmt * 0.75) * density;

    float3 paper = float3(0.97, 0.95, 0.90);
    float  fibers = (SpFbm(e.uv * float2(e.aspect, 1.0) * 45.0, 3) - 0.5) * 0.09 * paperAmt;
    paper = saturate(paper + fibers);

    float3 print1 = lerp(paper, paper * e.values.rgb,  saturate(inkMask1));
    float3 print2 = lerp(print1, print1 * e.values2.rgb, saturate(inkMask2));

    float3 outRgb = lerp(e.color.rgb, saturate(print2), mixAmt);
    return float4(outRgb, e.color.a);
}
