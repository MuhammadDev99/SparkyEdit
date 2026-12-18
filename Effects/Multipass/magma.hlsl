// Molten Magma Veins: charred obsidian + incandescent SpBlackbody magma fissures.
// values : x Vein Scale   y Heat (%)   z Obsidian (%)   w Speed (%)
// values2: x Glow (%)     y Mix (%)
// sparky:multipass
// sparky:linear

float4 Lava(EffectInput e)
{
    float scale = max(e.values.x, 1.5);
    float heat  = e.values.y / 100.0;
    float spd   = e.values.w / 100.0;

    float2 p = float2(e.uv.x * e.aspect, e.uv.y) * scale;
    float2 wp = SpDomainWarp(p, 0.45, e.time * spd * 0.4);
    float3 vor = SpVoronoi(wp);
    float  crack = 1.0 - smoothstep(0.02, 0.16, vor.y - vor.x);

    float  luma = SpLuma(Fetch(e.uv).rgb);
    float  temp = saturate(crack * (0.45 + 0.75 * luma) + pow(luma, 3.0) * 0.45);
    float3 lavaCol = SpBlackbody(lerp(1100.0, 3600.0, temp)) * temp * heat * 2.2;
    return float4(lavaCol, 1.0);
}

float4 Glow(EffectInput e)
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
    float obs    = saturate(e.values.z / 100.0);
    float glow   = e.values2.x / 100.0;
    float mixAmt = saturate(e.values2.y / 100.0);

    float3 lin = SpSrgbToLinear(max(e.color.rgb, 0.0));
    float3 charred = SpSaturation(lin, 0.15) * 0.25;
    float3 base = lerp(lin, charred, obs);

    float3 lava = FetchPass(SPARKY_PASS_LAVA, e.uv).rgb;
    float3 halo = FetchPass(SPARKY_PASS_GLOW, e.uv).rgb * glow;

    float3 outLin = base + (lava + halo) * e.color.a;
    outLin = SpTonemapAgx(max(outLin, 0.0) * 1.15);

    float3 rgb = SpLinearToSrgb(saturate(outLin));
    rgb = SpDither8(rgb, SpUvToPixel(e.uv, e.aspect, 1080.0));
    return float4(lerp(e.color.rgb, rgb, mixAmt), e.color.a);
}
