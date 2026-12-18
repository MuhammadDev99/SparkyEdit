// Vintage Prism Bokeh: golden-angle disc gather in linear HDR with chromatic ring.
// values : x Radius (px)   y Highlight Boost (%)   z Chroma Ring (%)   w Center Sharp (%)
// values2: x Mix (%)
// sparky:multipass
// sparky:linear

float4 Bokeh(EffectInput e)
{
    float2 px     = PassTexel() * clamp(e.values.x, 0.5, 35.0) * 0.5;
    float  hiB    = e.values.y / 100.0;
    float  chroma = saturate(e.values.z / 100.0) * 0.16;

    float3 sum  = float3(0.0, 0.0, 0.0);
    float3 wSum = float3(0.0, 0.0, 0.0);
    const float golden = 2.3999632;

    [unroll] for (int i = 0; i < 16; i++)
    {
        float r = sqrt(((float)i + 0.5) / 16.0);
        float a = (float)i * golden;
        float2 dir = float2(cos(a), sin(a)) * r;

        float3 cR = SpSrgbToLinear(max(Fetch(saturate(e.uv + dir * px * (1.0 + chroma))).rgb, 0.0));
        float3 cG = SpSrgbToLinear(max(Fetch(saturate(e.uv + dir * px)).rgb, 0.0));
        float3 cB = SpSrgbToLinear(max(Fetch(saturate(e.uv + dir * px * (1.0 - chroma))).rgb, 0.0));
        float3 c  = float3(cR.r, cG.g, cB.b);

        float lum = SpLuma(c);
        float3 w  = 1.0 + pow(saturate(lum), 3.0) * hiB * 6.0;
        sum  += c * w;
        wSum += w;
    }

    return float4(sum / max(wSum, 1e-4), 1.0);
}

float4 Final(EffectInput e)
{
    float sharpR = saturate(e.values.w / 100.0);
    float mixAmt = saturate(e.values2.x / 100.0);

    float3 sharp = SpSrgbToLinear(max(e.color.rgb, 0.0));
    float3 blur  = FetchPass(SPARKY_PASS_BOKEH, e.uv).rgb;

    float dist = length(SpCentered(e.uv, e.aspect));
    float mask = smoothstep(0.05, 0.45, dist);
    float blend = lerp(1.0, mask, sharpR) * mixAmt;

    float3 outLin = lerp(sharp, blur, blend);
    outLin = SpTonemapAgx(max(outLin, 0.0) * 1.15);

    float3 rgb = SpLinearToSrgb(saturate(outLin));
    rgb = SpDither8(rgb, SpUvToPixel(e.uv, e.aspect, 1080.0));
    return float4(rgb, e.color.a);
}
