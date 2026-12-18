// Cyberpunk Wet Street: rain-rippled puddle reflection + falling rain streaks.
// values : x Horizon (%)   y Reflect Strength (%)   z Ripples (%)   w Rain Streaks (%)
// values2: x Speed (%)     y Neon Boost (%)
// sparky:frame

float4 Effect(EffectInput e)
{
    float horiz   = clamp(e.values.x / 100.0, 0.25, 0.92);
    float reflStr = saturate(e.values.y / 100.0);
    float ripAmt  = (e.values.z / 100.0) * 0.015;
    float rainAmt = e.values.w / 100.0;
    float spd     = e.values2.x / 100.0;
    float nBoost  = e.values2.y / 100.0;

    float t = e.time * spd;
    float3 col = e.color.rgb;

    if (e.uv.y > horiz)
    {
        float d = e.uv.y - horiz;
        float2 rp = float2(e.uv.x * e.aspect * 18.0, d * 55.0);
        float  w1 = sin(rp.y * 2.5 - t * 6.0 + SpPerlin(rp * 0.6) * 4.0);
        float2 rOff = float2(w1 * 0.45, w1 * 1.1) * ripAmt * saturate(d * 4.0);

        float2 reflUv = saturate(float2(e.uv.x + rOff.x, horiz - d * 1.05 + rOff.y));
        float3 refl = Fetch(reflUv).rgb;
        refl *= (1.0 + nBoost * 0.45 * pow(SpLuma(refl), 1.5));

        float fade = smoothstep(0.0, 0.04, d) * (1.0 - smoothstep(0.15, 0.55, d) * 0.35);
        col = lerp(col * 0.45, refl, reflStr * fade);
    }

    // Falling diagonal rain streaks across the frame
    float2 ruv = float2(e.uv.x * e.aspect + e.uv.y * 0.14, e.uv.y) * float2(42.0, 7.0);
    ruv.y -= t * 9.0;
    float2 rid = floor(ruv);
    float2 rf  = frac(ruv);
    float  rh  = SpHash12(rid);
    float  streak = step(0.72, rh) * (1.0 - smoothstep(0.0, 0.08, abs(rf.x - 0.5))) * smoothstep(0.0, 0.5, rf.y) * (1.0 - smoothstep(0.5, 1.0, rf.y));
    col = saturate(col + float3(0.65, 0.85, 1.0) * streak * rainAmt * 0.42);

    return float4(col, e.color.a);
}
