// Underwater Abyss: fluid wave refraction, animated caustics, water absorption, bubbles.
// values : xyzw Water Tint
// values2: x Depth Tint (%)   y Wave (%)   z Caustics (%)   w Speed (%)
// values3: x Bubbles (%)      y Mix (%)
// sparky:frame

float4 Effect(EffectInput e)
{
    float tintAmt = saturate(e.values2.x / 100.0);
    float waveAmt = (e.values2.y / 100.0) * 0.014;
    float causAmt = e.values2.z / 100.0;
    float spd     = e.values2.w / 100.0;
    float bubAmt  = saturate(e.values3.x / 100.0);
    float mixAmt  = saturate(e.values3.y / 100.0);

    float t = e.time * spd;
    float2 p = float2(e.uv.x * e.aspect, e.uv.y);
    float2 wOff = SpCurl(p * 3.5, t * 0.65) * waveAmt;

    float3 src = Fetch(saturate(e.uv + wOff)).rgb;

    // Water absorbs red channel more strongly
    float3 absorbed = src * lerp(float3(1.0, 1.0, 1.0), e.values.rgb * float3(0.65, 1.15, 1.25), tintAmt);

    // Procedural Voronoi caustics
    float3 v1 = SpVoronoi(p * 6.0 + float2(t * 0.35, -t * 0.25));
    float3 v2 = SpVoronoi(p * 8.5 + float2(-t * 0.28, t * 0.32));
    float caus = pow(saturate(1.0 - abs(v1.y - v1.x) * 3.5), 3.0) * 0.6 + pow(saturate(1.0 - abs(v2.y - v2.x) * 3.5), 3.0) * 0.4;
    absorbed += e.values.rgb * caus * causAmt * (1.2 - e.uv.y * 0.7);

    // Rising soft bokeh bubbles
    float2 bp = p * 9.0 + float2(sin(p.y * 5.0 + t) * 0.2, t * 0.9);
    float2 bid = floor(bp);
    float2 bf  = frac(bp) - 0.5;
    float  bh  = SpHash12(bid);
    float  bMask = step(1.0 - 0.16 * bubAmt, bh) * (1.0 - smoothstep(0.08, 0.22, length(bf)));
    absorbed = saturate(absorbed + float3(0.75, 0.95, 1.0) * bMask * 0.55);

    return float4(lerp(e.color.rgb, absorbed, mixAmt), e.color.a);
}
