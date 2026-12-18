// Dimensional Sling Portal: spinning fiery spark ring + heat shimmer.
// values : xyzw Fire Color
// values2: xy Centre (0..1)   z Radius (%)   w Intensity (%)
// values3: x Spin Speed (%)   y Sparks (%)   z Heat Warp (%)
// sparky:frame

float4 Effect(EffectInput e)
{
    float2 center = e.values2.xy;
    float  rad    = max(e.values2.z / 100.0, 0.03);
    float  inten  = e.values2.w / 100.0;
    float  spin   = e.values3.x / 100.0;
    float  sparks = e.values3.y / 100.0;
    float  warp   = (e.values3.z / 100.0) * 0.015;

    float2 p = (e.uv - center) * float2(e.aspect, 1.0);
    float  r = length(p);
    float  ang = atan2(p.y, p.x);
    float  t = e.time * spin * 2.2;

    float  ringDist = abs(r - rad);
    float  heatMask = exp(-ringDist * 18.0);
    float2 hOff = SpCurl(p * 12.0, t * 0.6) * warp * heatMask;
    float3 src  = Fetch(saturate(e.uv + hOff)).rgb;

    // Tangential spinning spark arcs around the ring
    float  swirlAng = ang + t + (r - rad) * 8.0;
    float  arc1 = pow(SpRidged(float2(swirlAng * 2.5, r * 14.0 - t * 0.8), 3), 2.2);
    float  arc2 = pow(SpRidged(float2(swirlAng * 4.5 - t * 0.7, r * 22.0), 3), 3.0);

    float  core = exp(-pow(ringDist / 0.018, 2.0));
    float  halo = exp(-ringDist / 0.065) * 0.55;
    float  sparkField = exp(-ringDist / 0.14) * (arc1 * 0.65 + arc2 * 0.85) * sparks;

    float3 fireCol = e.values.rgb * (halo + sparkField) * inten;
    fireCol += lerp(e.values.rgb, float3(1.0, 0.96, 0.85), 0.75) * core * inten * 1.4;

    float3 rgb = SpBlendScreen(src, saturate(fireCol * e.color.a));
    rgb = SpDither8(rgb, SpUvToPixel(e.uv, e.aspect, 1080.0));
    return float4(rgb, e.color.a);
}
