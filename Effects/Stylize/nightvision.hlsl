// Night Vision Goggles: Gen-3 green or white-phosphor NVG scope.
// values : x Phosphor (0=Green, 1=White)   y Gain (%)   z Noise (%)   w Scanlines (%)
// values2: x Vignette (%)   y Barrel (%)   z Bloom (%)   w Mix (%)
// sparky:frame

float4 Effect(EffectInput e)
{
    int   mode   = clamp((int)(e.values.x + 0.5), 0, 1);
    float gain   = e.values.y / 100.0;
    float noise  = saturate(e.values.z / 100.0);
    float scan   = saturate(e.values.w / 100.0);
    float vig    = saturate(e.values2.x / 100.0);
    float barrel = (e.values2.y / 100.0) * 0.6;
    float bloom  = e.values2.z / 100.0;
    float mixAmt = saturate(e.values2.w / 100.0);

    float2 uv = SpBarrel(e.uv, barrel, e.aspect);
    float3 src = Fetch(saturate(uv)).rgb;
    float luma = SpLuma(src);

    // Highlight tube bloom
    float2 b = float2(0.004 / max(e.aspect, 0.1), 0.004);
    float avgL = (
        SpLuma(Fetch(saturate(uv + float2(-b.x, -b.y))).rgb) +
        SpLuma(Fetch(saturate(uv + float2( b.x, -b.y))).rgb) +
        SpLuma(Fetch(saturate(uv + float2(-b.x,  b.y))).rgb) +
        SpLuma(Fetch(saturate(uv + float2( b.x,  b.y))).rgb)
    ) * 0.25;
    float hiBloom = max(avgL - 0.55, 0.0) * bloom * 1.8;

    float nv = saturate(pow(saturate(luma), 0.8) * gain + hiBloom);
    float sc = (SpIgn(SpUvToPixel(uv, e.aspect, 1080.0) + float2(e.time * 53.0, e.time * 29.0)) - 0.5) * 0.22 * noise;
    nv = saturate(nv + sc);

    float sl = lerp(1.0, 0.72 + 0.28 * sin(uv.y * 340.0), scan);
    nv *= sl;

    float3 phos = (mode == 0)
        ? float3(nv * 0.28 + nv * nv * 0.35, nv * 1.05, nv * 0.36 + nv * nv * 0.25)
        : float3(nv * 0.85, nv * 0.94, nv * 1.05);

    float r = length(SpCentered(e.uv, e.aspect));
    float scopeMask = 1.0 - smoothstep(0.46 - vig * 0.14, 0.50, r);
    phos *= lerp(1.0, scopeMask, vig);

    return float4(lerp(e.color.rgb, saturate(phos), mixAmt), e.color.a);
}
