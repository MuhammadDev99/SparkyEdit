// Fluid Curl Warp: divergence-free curl noise advection with chromatic split.
// values : x Amount (%)   y Scale   z Speed (%)   w Chroma (%)
// values2: x Detail (%)   y Mix (%)
// sparky:frame

float4 Effect(EffectInput e)
{
    float amt    = (e.values.x / 100.0) * 0.045;
    float scale  = e.values.y;
    float spd    = e.values.z / 100.0;
    float chroma = saturate(e.values.w / 100.0) * 0.25;
    float detail = saturate(e.values2.x / 100.0);
    float mixAmt = saturate(e.values2.y / 100.0);

    float2 p = float2(e.uv.x * e.aspect, e.uv.y) * scale;
    float2 flow = SpCurl(p, e.time * spd * 0.65);
    if (detail > 0.01)
        flow += SpCurl(p * 2.3 + 5.7, e.time * spd * 0.9) * (0.45 * detail);

    float2 off = flow * amt * float2(1.0 / max(e.aspect, 0.1), 1.0);
    float  r = Fetch(saturate(e.uv + off * (1.0 + chroma))).r;
    float  g = Fetch(saturate(e.uv + off)).g;
    float  b = Fetch(saturate(e.uv + off * (1.0 - chroma))).b;

    return float4(lerp(e.color.rgb, float3(r, g, b), mixAmt), e.color.a);
}
