// Studded Brick Mosaic: interlocking plastic toy bricks with 3D studs.
// values : x Brick Count   y Stud Height (%)   z Gloss (%)   w Seam Depth (%)
// values2: x Saturation (%)   y Mix (%)
// sparky:frame

float4 Effect(EffectInput e)
{
    float count  = max(e.values.x, 6.0);
    float studH  = saturate(e.values.y / 100.0);
    float gloss  = e.values.z / 100.0;
    float seamD  = saturate(e.values.w / 100.0);
    float sat    = e.values2.x / 100.0;
    float mixAmt = saturate(e.values2.y / 100.0);

    float2 p    = float2(e.uv.x * e.aspect, e.uv.y) * count;
    float2 cell = floor(p);
    float2 f    = frac(p) - 0.5;

    float2 sampleUv = saturate(float2((cell + 0.5) / float2(count * max(e.aspect, 0.1), count)));
    float3 brickCol = SpSaturation(Fetch(sampleUv).rgb, sat);

    // Circular raised stud + shadow
    float  dStud  = length(f);
    float  dShad  = length(f - float2(0.05, 0.06));
    float  stud   = 1.0 - smoothstep(0.27, 0.30, dStud);
    float  shadow = (1.0 - smoothstep(0.27, 0.34, dShad)) * (1.0 - stud);

    float2 sNorm = f / max(dStud, 1e-4);
    float  rimLit = saturate(dot(-sNorm, normalize(float2(-0.6, -0.7)))) * stud * studH;
    float  spec   = pow(saturate(1.0 - length(f - float2(-0.10, -0.10)) * 4.5), 3.0) * gloss * studH;

    // Outer brick seam groove
    float  edge   = max(abs(f.x), abs(f.y));
    float  groove = smoothstep(0.44, 0.50, edge) * seamD;

    float3 col = brickCol * (1.0 - shadow * 0.35 - groove * 0.55) + rimLit * 0.22 * brickCol + spec * 0.55;
    return float4(lerp(e.color.rgb, saturate(col), mixAmt), e.color.a);
}
