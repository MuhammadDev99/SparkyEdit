// Cross-Stitch Embroidery: 3D-shaded X-shaped threads over woven linen fabric.
// values : xyzw Fabric Color
// values2: x Stitch Size   y Thread Width (%)   z Sheen (%)   w Saturation (%)
// values3: x Mix (%)
// sparky:frame

float4 Effect(EffectInput e)
{
    float scale  = max(e.values2.x, 8.0);
    float tWidth = lerp(0.08, 0.34, saturate(e.values2.y / 100.0));
    float sheen  = saturate(e.values2.z / 100.0);
    float sat    = e.values2.w / 100.0;
    float mixAmt = saturate(e.values3.x / 100.0);

    float2 p    = float2(e.uv.x * e.aspect, e.uv.y) * scale;
    float2 cell = floor(p);
    float2 f    = frac(p) - 0.5;

    float2 sampleUv = saturate(float2((cell + 0.5) / float2(scale * max(e.aspect, 0.1), scale)));
    float3 threadCol = SpSaturation(Fetch(sampleUv).rgb, sat);

    // Two diagonal stitches forming an X
    float d1 = abs(f.x - f.y) * 0.7071067;
    float d2 = abs(f.x + f.y) * 0.7071067;

    float m1 = 1.0 - smoothstep(tWidth * 0.65, tWidth, d1);
    float m2 = 1.0 - smoothstep(tWidth * 0.65, tWidth, d2);
    float xMask = saturate(max(m1, m2)) * (1.0 - smoothstep(0.45, 0.52, max(abs(f.x), abs(f.y))));

    // Thread shading (round yarn highlight)
    float shade1 = 1.0 - (d1 / max(tWidth, 0.01)) * 0.45;
    float shade2 = 1.0 - (d2 / max(tWidth, 0.01)) * 0.45;
    float shade  = (m1 > m2) ? shade1 : shade2 * 0.92;
    float3 yarn  = threadCol * (0.72 + 0.52 * shade * (0.6 + 0.4 * sheen));

    // Linen weave backdrop
    float weave = (sin(f.x * 18.0) * sin(f.y * 18.0)) * 0.06;
    float3 cloth = saturate(e.values.rgb + weave);

    float3 outRgb = lerp(cloth, saturate(yarn), xMask);
    return float4(lerp(e.color.rgb, outRgb, mixAmt), e.color.a);
}
