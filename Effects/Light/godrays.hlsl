// God Rays: volumetric radial light beams in linear HDR with jittered raymarch, soft threshold knee, and spill-out padding.
// sparky:pad
// sparky:frame
//
// values  : x Intensity (%)  y Length (%)  z Threshold (%)  w Falloff (%)
// values2 : xy Source (uv)   z Warmth (%)  w/values3.x pad room (reserved)

float4 Effect(EffectInput e)
{
    float intensity = max(e.values.x / 100.0, 0.0);
    float lengthAmt = saturate(e.values.y / 100.0);
    if (intensity < 0.001 || lengthAmt < 0.001)
        return e.color;

    float thLin   = SpSrgbToLinear(saturate(e.values.z / 100.0).xxx).x;
    float falloff = lerp(1.5, 5.5, saturate(e.values.w / 100.0));
    float2 srcUv  = e.values2.xy;
    float warmth  = clamp(e.values2.z / 100.0, -1.0, 1.0);
    bool  room    = e.values2.w > 0.0 || e.values3.x > 0.0;

    float2 delta  = (srcUv - e.uv) * (lengthAmt * 0.65);
    float  jitter = SpIgn(SpUvToPixel(e.uv, e.aspect, 1080.0));

    float3 acc  = 0.0;
    float  wsum = 0.0;
    const int STEPS = 32;
    [unroll]
    for (int i = 0; i < STEPS; i++)
    {
        float  t   = ((float)i + jitter) / (float)STEPS;
        float2 q   = e.uv + delta * t;
        bool   on  = q.x >= 0.0 && q.x <= 1.0 && q.y >= 0.0 && q.y <= 1.0;
        float4 s   = Fetch(saturate(q));
        float  tap = (room && !on) ? 0.0 : s.a;
        float3 lin = SpSrgbToLinear(max(s.rgb, 0.0)) * tap;

        float br   = max(lin.r, max(lin.g, lin.b));
        float knee = max(thLin * 0.6, 0.03);
        float soft = clamp(br - thLin + knee, 0.0, 2.0 * knee);
        soft       = soft * soft / (4.0 * knee);
        float k    = max(soft, br - thLin) / max(br, 0.0001);

        float w = exp(-t * falloff);
        acc  += lin * k * w;
        wsum += w;
    }

    float3 rays = (acc / max(wsum, 0.0001)) * intensity * 2.2;
    float3 tint = lerp(float3(0.80, 0.92, 1.15), float3(1.18, 0.96, 0.72), warmth * 0.5 + 0.5);
    rays *= tint;

    float3 srcLin = SpSrgbToLinear(max(e.color.rgb, 0.0));
    float3 sumLin = srcLin + rays;
    const float kneeTop = 0.8;
    float3 overLit  = max(sumLin - kneeTop, 0.0);
    float3 overHalo = max(rays - kneeTop, 0.0);
    float3 litSrgb  = SpLinearToSrgb(min(sumLin, kneeTop) + (1.0 - kneeTop) * (1.0 - exp(-overLit / (1.0 - kneeTop))));
    float3 haloSrgb = SpLinearToSrgb(min(rays, kneeTop) + (1.0 - kneeTop) * (1.0 - exp(-overHalo / (1.0 - kneeTop))));

    float  a     = e.color.a;
    float  ga    = saturate(max(haloSrgb.r, max(haloSrgb.g, haloSrgb.b)));
    float3 light = haloSrgb / max(ga, 0.0001);
    float  outA  = a + ga * (1.0 - a);
    float3 rgb   = (litSrgb * a + light * ga * (1.0 - a)) / max(outA, 0.0001);
    rgb          = outA > 0.0001 ? SpDither8(rgb, SpUvToPixel(e.uv, e.aspect, 1080.0)) : e.color.rgb;
    return float4(rgb, outA);
}
