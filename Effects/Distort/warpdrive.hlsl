// Hyper-Speed Warp Drive: radial zoom blur + relativistic star-streak tunnel.
// values : xyzw Streak Color
// values2: xy Centre (0..1)   z Warp Amount (%)   w Star Streaks (%)
// values3: x Speed (%)       y Chroma (%)
// sparky:frame

float4 Effect(EffectInput e)
{
    float2 center = e.values2.xy;
    float  warp   = (e.values2.z / 100.0) * 0.25;
    float  stars  = e.values2.w / 100.0;
    float  spd    = e.values3.x / 100.0;
    float  chroma = saturate(e.values3.y / 100.0) * 0.035;

    float2 d = e.uv - center;
    float  r = length(d * float2(e.aspect, 1.0));
    float2 dir = (r > 1e-4) ? (d / max(length(d), 1e-4)) : float2(0.0, 0.0);

    float3 sum = float3(0.0, 0.0, 0.0);
    [unroll] for (int i = 0; i < 8; i++)
    {
        float fi = (float)i / 7.0;
        float scale = 1.0 - fi * warp * saturate(r * 1.8);
        float2 suv = center + d * scale;
        float cr = Fetch(saturate(suv + dir * chroma * fi)).r;
        float cg = Fetch(saturate(suv)).g;
        float cb = Fetch(saturate(suv - dir * chroma * fi)).b;
        sum += float3(cr, cg, cb);
    }
    float3 col = sum / 8.0;

    // Radial star-streak tunnel
    float ang = atan2(d.y, d.x * e.aspect) * 32.0;
    float rayId = floor(ang);
    float rayF  = abs(frac(ang) - 0.5) * 2.0;
    float h = SpHash11(rayId * 7.3);
    float streakPhase = frac(log(max(r, 0.01)) * 1.4 - e.time * spd * (1.2 + h) + h * 5.0);
    float streak = (1.0 - smoothstep(0.0, 0.35, rayF)) * smoothstep(0.35, 0.95, streakPhase) * smoothstep(0.06, 0.25, r);
    float3 starCol = lerp(e.values.rgb, float3(1.0, 1.0, 1.0), streakPhase * 0.65) * streak * stars * 1.35;

    float3 rgb = SpBlendScreen(col, saturate(starCol * e.color.a));
    return float4(rgb, e.color.a);
}
