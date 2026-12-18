// Prismatic Supernova Rays: volumetric rainbow-dispersed god-rays in linear HDR.
// values : xy Centre (0..1)   z Threshold (%)   w Ray Length (%)
// values2: x Intensity (%)    y Rainbow (%)     z Decay (%)
// sparky:multipass
// sparky:linear

float4 Bright(EffectInput e)
{
    float3 lin = SpSrgbToLinear(max(FetchPremul(e.uv).rgb, 0.0));
    float  thr = e.values.z / 100.0;
    float  lum = max(lin.r, max(lin.g, lin.b));
    float  k   = smoothstep(thr * 0.65, thr + 0.25, lum);
    return float4(lin * k, 1.0);
}

float4 Rays(EffectInput e)
{
    float2 center  = e.values.xy;
    float  rayLen  = (e.values.w / 100.0) * 0.65;
    float  rainbow = saturate(e.values2.y / 100.0);
    float  decay   = saturate(e.values2.z / 100.0);

    float2 delta = (e.uv - center) * (rayLen / 16.0);
    float2 uv    = e.uv;
    float3 sum   = float3(0.0, 0.0, 0.0);
    float  illum = 1.0;

    [unroll] for (int i = 0; i < 16; i++)
    {
        uv -= delta;
        float3 s = Fetch(saturate(uv)).rgb;
        float  t = (float)i / 15.0;
        float3 prism = lerp(float3(1.0, 1.0, 1.0), SpPalette(t * 1.1, float3(0.65, 0.65, 0.65), float3(0.45, 0.45, 0.45), float3(1.0, 1.0, 1.0), float3(0.0, 0.33, 0.67)), rainbow);
        sum   += s * prism * illum;
        illum *= decay;
    }

    return float4(sum / 10.0, 1.0);
}

float4 Final(EffectInput e)
{
    float inten = e.values2.x / 100.0;
    float3 lin  = SpSrgbToLinear(max(e.color.rgb, 0.0));
    float3 rays = FetchPass(SPARKY_PASS_RAYS, e.uv).rgb * inten;

    float3 outLin = lin + rays * e.color.a;
    outLin = SpTonemapAgx(max(outLin, 0.0) * 1.15);

    float3 rgb = SpLinearToSrgb(saturate(outLin));
    rgb = SpDither8(rgb, SpUvToPixel(e.uv, e.aspect, 1080.0));
    return float4(rgb, e.color.a);
}
