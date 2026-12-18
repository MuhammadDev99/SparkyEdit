// Prism Clone Filter: overlapping optical diopter ghost clones.
// values : x Clones (2..5)   y Spread (%)   z Angle (deg)   w Blend (%)
// values2: x Chroma (%)      y Spin Speed (deg/s)
// sparky:frame

float4 Effect(EffectInput e)
{
    int   clones = clamp((int)(e.values.x + 0.5), 2, 5);
    float spread = e.values.y / 100.0;
    float baseA  = radians(e.values.z + e.time * e.values2.y);
    float blend  = saturate(e.values.w / 100.0);
    float chroma = saturate(e.values2.x / 100.0) * 0.015;

    float3 sum = e.color.rgb;
    float  wSum = 1.0;
    float2 aspectScale = float2(1.0 / max(e.aspect, 0.1), 1.0);

    [unroll] for (int i = 0; i < 5; i++)
    {
        if (i < clones)
        {
            float a = baseA + (6.2831853 / (float)clones) * (float)i;
            float2 dir = float2(cos(a), sin(a));
            float2 off = dir * spread * aspectScale;
            float2 cuv = saturate(e.uv + off);
            float  r = Fetch(saturate(cuv + dir * chroma)).r;
            float  g = Fetch(cuv).g;
            float  b = Fetch(saturate(cuv - dir * chroma)).b;
            sum += float3(r, g, b) * blend;
            wSum += blend;
        }
    }

    float3 avg = sum / wSum;
    float3 screenAdd = max(avg, e.color.rgb * 0.85);
    return float4(saturate(lerp(avg, screenAdd, 0.35)), e.color.a);
}
