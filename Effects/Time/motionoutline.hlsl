// Motion-Diff Neon Trails: temporal difference glowing silhouettes.
// values : xyzw Color 1
// values2: xyzw Color 2
// values3: x Sensitivity (%)   y Glow (%)   z Background (%)   w Spread (%)
// sparky:time(-2, 2)

float4 Effect(EffectInput e)
{
    if (HasTemporal() < 0.5)
        return e.color;

    float sens = lerp(0.28, 0.02, saturate(e.values3.x / 100.0));
    float glow = e.values3.y / 100.0;
    float bg   = saturate(e.values3.z / 100.0);
    float spr  = saturate(e.values3.w / 100.0);

    float3 cur = e.color.rgb;
    float3 m1  = FetchAt(e.uv, -1).rgb;
    float3 m2  = FetchAt(e.uv, -2).rgb;
    float3 p1  = FetchAt(e.uv,  1).rgb;

    float dPast = length(cur - m1) * 0.57735;
    float dWide = length(cur - m2) * 0.57735 * spr;
    float dNext = length(p1  - cur) * 0.57735;

    float motionA = smoothstep(sens * 0.5, sens * 2.2, max(dPast, dNext));
    float motionB = smoothstep(sens * 0.5, sens * 2.5, dWide);

    float3 neon = e.values.rgb * motionA + e.values2.rgb * motionB * 0.85;
    float3 rgb  = saturate(cur * bg + neon * glow * e.color.a);
    return float4(rgb, e.color.a);
}
