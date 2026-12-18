// Liquid Ink Smoke: curl-advected smoky tendrils + glowing ember burn edge.
// values : xyzw Smoke Color
// values2: xyzw Edge Color
// values3: x Progress (%)   y Turbulence (%)   z Scale   w Speed (%)
// values4: x Edge Glow (%)
// sparky:frame

float4 Effect(EffectInput e)
{
    float prog  = saturate(e.values3.x / 100.0);
    float turb  = e.values3.y / 100.0;
    float scale = e.values3.z;
    float spd   = e.values3.w / 100.0;
    float glow  = e.values4.x / 100.0;

    float t = e.time * spd * 0.45;
    float2 p = float2(e.uv.x * e.aspect, e.uv.y) * scale;
    float2 flow = SpCurl(p, t) * 0.025 * turb;

    float3 src = Fetch(saturate(e.uv + flow * prog)).rgb;
    float  n   = SpFbm(p + flow * 12.0, 4);

    float  thr = lerp(-0.15, 1.15, prog);
    float  smokeMask = smoothstep(thr - 0.14, thr + 0.14, n);
    float  edgeBand  = exp(-pow((n - thr) / 0.06, 2.0));

    float3 outRgb = lerp(e.values.rgb, src, smokeMask);
    outRgb = saturate(outRgb + e.values2.rgb * edgeBand * glow * 1.4);

    return float4(outRgb, e.color.a);
}
