// Plasma Energy Field: domain-warped ridged electric filaments.
// values : xyzw Color 1
// values2: xyzw Color 2
// values3: x Intensity (%)   y Scale   z Speed (%)   w Warp (%)
// values4: x Sharpness (%)
// sparky:frame
// sparky:pointwise

float4 Effect(EffectInput e)
{
    float inten = e.values3.x / 100.0;
    float scale = e.values3.y;
    float spd   = e.values3.z / 100.0;
    float warp  = e.values3.w / 100.0;
    float sharp = lerp(1.2, 4.5, saturate(e.values4.x / 100.0));

    float t = e.time * spd * 0.45;
    float2 p = float2(e.uv.x * e.aspect, e.uv.y) * scale;
    float2 wp = SpDomainWarp(p, warp * 0.85, t);
    float  r1 = pow(SpRidged(wp + float2(t * 0.2, -t * 0.15), 3), sharp);
    float  r2 = pow(SpRidged(wp * 1.4 - float2(t * 0.15, t * 0.22), 3), sharp);

    float3 plasma = e.values.rgb * r1 + e.values2.rgb * r2;
    plasma = plasma * inten * 1.35;

    float3 rgb = SpBlendScreen(e.color.rgb, saturate(plasma * e.color.a));
    rgb = SpDither8(rgb, SpUvToPixel(e.uv, e.aspect, 1080.0));
    return float4(rgb, e.color.a);
}
