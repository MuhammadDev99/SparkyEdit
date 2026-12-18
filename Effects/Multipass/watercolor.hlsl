// Wet Watercolor: domain-warped pigment bleed + edge pooling + cold-press paper.
// values : x Bleed (%)   y Edge Darken (%)   z Paper Grain (%)   w Warp (%)
// values2: x Saturation (%)   y Mix (%)
// sparky:multipass

float4 Bleed(EffectInput e)
{
    float2 px = PassTexel() * (1.0 + (e.values.x / 100.0) * 3.0);
    float  warpAmt = (e.values.w / 100.0) * 0.006;
    float2 flow = SpCurl(e.uv * 8.0, 0.0) * warpAmt;

    float3 sum = float3(0.0, 0.0, 0.0);
    float wSum = 0.0;
    [unroll] for (int y = -1; y <= 1; y++)
    {
        [unroll] for (int x = -1; x <= 1; x++)
        {
            float w = exp(-0.4 * (float)(x * x + y * y));
            sum += Fetch(saturate(e.uv + flow + float2(x, y) * px)).rgb * w;
            wSum += w;
        }
    }
    return float4(sum / wSum, 1.0);
}

float4 Final(EffectInput e)
{
    float bleedAmt = saturate(e.values.x / 100.0);
    float edgeDark = e.values.y / 100.0;
    float paperAmt = saturate(e.values.z / 100.0);
    float sat      = e.values2.x / 100.0;
    float mixAmt   = saturate(e.values2.y / 100.0);

    float3 bleed = FetchPass(SPARKY_PASS_BLEED, e.uv).rgb;
    float3 base  = lerp(e.color.rgb, bleed, saturate(bleedAmt * 0.85));

    // Pigment pooling: darken boundaries where pigment settles
    float edgePool = saturate(length(e.color.rgb - bleed) * 3.0) * edgeDark;
    base *= (1.0 - edgePool * 0.55);

    base = SpSaturation(base, sat);

    // Cold-press paper tooth
    float paper = (SpFbm(e.uv * float2(e.aspect, 1.0) * 65.0, 3) - 0.5) * 0.14 * paperAmt;
    base = saturate(base + paper);

    return float4(lerp(e.color.rgb, base, mixAmt), e.color.a);
}
