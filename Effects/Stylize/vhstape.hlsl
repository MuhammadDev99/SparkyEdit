// VHS Tape: YIQ chroma smear, rolling tracking bars, bottom head-switching tear, dropouts, and scanlines.
// sparky:frame
//
// values  : x Chroma Bleed (%)  y Tracking Noise (%)  z Tape Wear (%)  w Head Switch (%)
// values2 : x Scanlines (%)  y Sharpness (%)  z Speed (%)

float3 VhsToYiq(float3 c)
{
    return float3(
        dot(c, float3(0.299, 0.587, 0.114)),
        dot(c, float3(0.596, -0.274, -0.322)),
        dot(c, float3(0.211, -0.523, 0.312))
    );
}

float3 VhsToRgb(float3 yiq)
{
    return float3(
        yiq.x + 0.956 * yiq.y + 0.621 * yiq.z,
        yiq.x - 0.272 * yiq.y - 0.647 * yiq.z,
        yiq.x - 1.106 * yiq.y + 1.703 * yiq.z
    );
}

float4 Effect(EffectInput e)
{
    float bleed = max(e.values.x / 100.0, 0.0) * 0.012;
    float track = saturate(e.values.y / 100.0);
    float wear  = saturate(e.values.z / 100.0);
    float hsw   = saturate(e.values.w / 100.0);
    float scan  = saturate(e.values2.x / 100.0);
    float sharp = saturate(e.values2.y / 100.0);
    float t     = e.time * max(e.values2.z / 100.0, 0.0);

    float2 uv = e.uv;
    float lineY = floor(uv.y * 240.0) / 240.0;

    // Bottom head-switching horizontal tear
    float bot = smoothstep(0.91, 0.99, uv.y);
    uv.x += bot * hsw * (SpHash12(float2(lineY, floor(t * 24.0))) - 0.5) * 0.06;

    // Rolling tracking band + subtle horizontal jitter
    float bandPos = frac(t * 0.18);
    float band    = exp(-pow((uv.y - bandPos) / 0.045, 2.0));
    float jitter  = (SpHash12(float2(lineY * 41.0, floor(t * 30.0))) - 0.5) * 0.018 * track * (0.3 + band * 2.5);
    uv.x += jitter;

    // Luma + smeared chroma in YIQ space
    float4 cCenter = Fetch(saturate(uv));
    float  y       = VhsToYiq(cCenter.rgb).x;
    if (sharp > 0.001)
    {
        float yL = VhsToYiq(Fetch(saturate(uv - float2(0.0025, 0.0))).rgb).x;
        float yR = VhsToYiq(Fetch(saturate(uv + float2(0.0025, 0.0))).rgb).x;
        y += (y - 0.5 * (yL + yR)) * sharp * 0.9;
    }

    float2 iq = 0.0;
    [unroll]
    for (int k = -2; k <= 2; k++)
    {
        float3 s = Fetch(saturate(uv + float2((float)k * bleed, 0.0))).rgb;
        iq += VhsToYiq(s).yz;
    }
    iq /= 5.0;

    float3 rgb = saturate(VhsToRgb(float3(y, iq.x, iq.y)));

    // Tape dropout white/snow streaks + static snow in tracking band
    float dropSeed = SpHash12(float2(floor(uv.y * 240.0), floor(t * 18.0)));
    float dropout  = step(1.0 - wear * 0.035 - band * track * 0.12, dropSeed)
                   * smoothstep(0.3, 0.95, SpValueNoise(float2(uv.x * 18.0 + t * 5.0, lineY * 90.0)));
    rgb = lerp(rgb, float3(0.92, 0.92, 0.95), dropout * 0.85);

    // Subtle analog grain & scanlines
    float grain = (SpHash12(SpUvToPixel(uv, e.aspect, 480.0) + t * 17.0) - 0.5) * 0.08 * wear;
    float sl    = 1.0 - scan * 0.22 * (0.5 + 0.5 * sin(uv.y * 240.0 * 6.2831853));
    rgb = saturate((rgb + grain) * sl);

    return float4(rgb, cCenter.a);
}
