// Marbled Ink Fluid: iterative Ebru comb-wave & curl marbling distortion.
// values : x Swirl (%)   y Scale   z Comb Waves (%)   w Speed (%)
// values2: x Chroma (%)  y Mix (%)
// sparky:frame

float4 Effect(EffectInput e)
{
    float swirl  = (e.values.x / 100.0) * 0.04;
    float scale  = e.values.y;
    float comb   = (e.values.z / 100.0) * 0.05;
    float spd    = e.values.w / 100.0;
    float chroma = saturate(e.values2.x / 100.0) * 0.35;
    float mixAmt = saturate(e.values2.y / 100.0);

    float  t = e.time * spd * 0.55;
    float2 p = float2(e.uv.x * e.aspect, e.uv.y);

    float2 off = float2(0.0, 0.0);
    off.x += sin(p.y * scale * 2.2 + t) * comb;
    off.y += sin((p.x + off.x) * scale * 1.8 - t * 0.8) * comb;
    off   += SpCurl(p * scale * 0.8, t) * swirl;

    float2 aspectScale = float2(1.0 / max(e.aspect, 0.1), 1.0);
    float2 d = off * aspectScale;

    float3 col = float3(
        Fetch(saturate(e.uv + d * (1.0 + chroma))).r,
        Fetch(saturate(e.uv + d)).g,
        Fetch(saturate(e.uv + d * (1.0 - chroma))).b
    );

    return float4(lerp(e.color.rgb, col, mixAmt), e.color.a);
}
