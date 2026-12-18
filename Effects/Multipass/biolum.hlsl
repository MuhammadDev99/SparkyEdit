// Bioluminescent Pandora Glow: twilight indigo shadows + HDR cyan-violet glow + spores.
// values : xyzw Glow Color 1
// values2: xyzw Glow Color 2
// values3: x Intensity (%)   y Twilight (%)   z Spores (%)   w Threshold (%)
// sparky:multipass
// sparky:linear

float4 Extract(EffectInput e)
{
    float3 lin = SpSrgbToLinear(max(FetchPremul(e.uv).rgb, 0.0));
    float  lum = SpLuma(lin);
    float  thr = e.values3.w / 100.0;
    float  mask = smoothstep(thr * 0.5, thr + 0.35, lum);

    float3 c1 = SpSrgbToLinear(max(e.values.rgb, 0.0));
    float3 c2 = SpSrgbToLinear(max(e.values2.rgb, 0.0));
    float3 bioCol = lerp(c1, c2, saturate(sin(e.uv.x * 5.0 + e.uv.y * 4.0) * 0.5 + 0.5));
    return float4(bioCol * mask * (0.5 + lum * 1.5), 1.0);
}

float4 Bloom(EffectInput e)
{
    float2 px = PassTexel() * 2.4;
    float3 sum = float3(0.0, 0.0, 0.0);
    float wSum = 0.0;
    [unroll] for (int y = -1; y <= 1; y++)
    {
        [unroll] for (int x = -1; x <= 1; x++)
        {
            float w = exp(-0.35 * (float)(x * x + y * y));
            sum += Fetch(e.uv + float2(x, y) * px).rgb * w;
            wSum += w;
        }
    }
    return float4(sum / wSum, 1.0);
}

float4 Final(EffectInput e)
{
    float inten  = e.values3.x / 100.0;
    float twi    = saturate(e.values3.y / 100.0);
    float spores = e.values3.z / 100.0;

    float3 lin = SpSrgbToLinear(max(e.color.rgb, 0.0));
    float3 twilight = lin * float3(0.45, 0.55, 1.15) * 0.65;
    lin = lerp(lin, twilight, twi);

    float3 glow = FetchPass(SPARKY_PASS_BLOOM, e.uv).rgb * 1.15 + FetchPass(SPARKY_PASS_EXTRACT, e.uv).rgb * 0.45;
    lin += glow * inten * e.color.a;

    // Floating glowing micro-spores
    float2 sp = float2(e.uv.x * e.aspect, e.uv.y) * 16.0 + float2(sin(e.time * 0.6) * 0.4, -e.time * 0.45);
    float2 sid = floor(sp);
    float2 sf  = frac(sp) - 0.5;
    float  sh  = SpHash12(sid);
    float  sMask = step(0.86, sh) * (1.0 - smoothstep(0.04, 0.16, length(sf))) * (0.5 + 0.5 * sin(e.time * 4.0 + sh * 12.0));
    float3 spCol = lerp(SpSrgbToLinear(e.values.rgb), SpSrgbToLinear(e.values2.rgb), SpHash11(sh * 19.0));
    lin += spCol * sMask * spores * 1.5 * e.color.a;

    lin = SpTonemapAgx(max(lin, 0.0) * 1.15);
    float3 rgb = SpLinearToSrgb(saturate(lin));
    rgb = SpDither8(rgb, SpUvToPixel(e.uv, e.aspect, 1080.0));
    return float4(rgb, e.color.a);
}
