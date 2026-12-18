// Long-Exposure Light Trails: accumulates bright highlights over the temporal ring.
// values : xyzw Trail Tint
// values2: x Length (1..12)   y Threshold (%)   z Decay (%)   w Intensity (%)
// values3: x Hue Shift (deg)   y Tint Amount (%)
// sparky:time(-12, 0)
// sparky:linear

float4 Effect(EffectInput e)
{
    if (HasTemporal() < 0.5)
        return e.color;

    int   len       = clamp((int)(e.values2.x + 0.5), 1, 12);
    float thr       = e.values2.y / 100.0;
    float decay     = e.values2.z / 100.0;
    float intensity = e.values2.w / 100.0;
    float hueRad    = radians(e.values3.x);
    float tintAmt   = saturate(e.values3.y / 100.0);
    float3 tintLin  = SpSrgbToLinear(max(e.values.rgb, 0.0));

    float3 trail = float3(0.0, 0.0, 0.0);
    float  w = 1.0;

    [unroll] for (int i = 1; i <= 12; i++)
    {
        w *= decay;
        float4 s = FetchAt(e.uv, -i);
        float3 linS = SpSrgbToLinear(max(s.rgb, 0.0));
        float  lum = max(linS.r, max(linS.g, linS.b));
        float  hiMask = smoothstep(thr * 0.7, thr + 0.15, lum);
        float3 hi = linS * hiMask * s.a;
        if (i <= len)
            trail = max(trail, hi * w);
    }

    if (abs(hueRad) > 0.001)
        trail = max(SpHueRotate(trail, hueRad), 0.0);
    trail = lerp(trail, trail * tintLin * 1.4, tintAmt);

    float3 curLin = SpSrgbToLinear(max(e.color.rgb, 0.0));
    float3 outLin = curLin + trail * intensity * e.color.a;
    outLin = SpTonemapReinhard(outLin * 0.95) / SpTonemapReinhard(float3(0.95, 0.95, 0.95));

    float3 rgb = SpLinearToSrgb(saturate(outLin));
    rgb = SpDither8(rgb, SpUvToPixel(e.uv, e.aspect, 1080.0));
    return float4(rgb, e.color.a);
}
