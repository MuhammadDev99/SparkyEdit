// Datamosh: macroblock motion-vector smear & YCbCr chroma block glitch.
// sparky:frame
// sparky:time(-6, 0)
//
// values  : x Intensity (%)  y Block Size (px)  z Smear (%)  w Chroma Glitch (%)
// values2 : x Threshold (%)  y Speed (%)  z Seed

float4 Effect(EffectInput e)
{
    float intensity = saturate(e.values.x / 100.0);
    if (intensity < 0.002)
        return e.color;

    float blockPx  = clamp(e.values.y, 4.0, 96.0);
    float smearAmt = saturate(e.values.z / 100.0);
    float chromaG  = saturate(e.values.w / 100.0);
    float thresh   = saturate(e.values2.x / 100.0);
    float spd      = max(e.values2.y / 100.0, 0.0);
    float seed     = e.values2.z * 0.37;

    float2 grid   = float2(1280.0, 1280.0 / max(e.aspect, 0.25)) / blockPx;
    float2 blkId  = floor(e.uv * grid);
    float2 blkCtr = (blkId + 0.5) / grid;

    float  tStep = floor(e.time * (8.0 * spd + 0.001));
    float  rnd1  = SpHash12(blkId + float2(seed, tStep * 0.13));
    float  rnd2  = SpHash12(blkId * 1.7 + float2(tStep * 0.29, seed + 5.1));
    float  rnd3  = SpHash12(floor(blkId * 0.5) + float2(seed * 2.1, tStep * 0.07));

    float2 mv = float2(rnd1 - 0.5, rnd2 - 0.5) * 0.08 * intensity;

    float4 baseCol = e.color;
    if (HasTemporal() > 0.5)
    {
        // Estimate motion vector at block center from frame -2
        float4 p0 = FetchAt(blkCtr, 0);
        float4 px = FetchAt(saturate(blkCtr + float2(1.0 / grid.x, 0.0)), -2);
        float4 nx = FetchAt(saturate(blkCtr - float2(1.0 / grid.x, 0.0)), -2);
        float4 py = FetchAt(saturate(blkCtr + float2(0.0, 1.0 / grid.y)), -2);
        float4 ny = FetchAt(saturate(blkCtr - float2(0.0, 1.0 / grid.y)), -2);
        float2 grad = float2(SpLuma(px.rgb) - SpLuma(nx.rgb), SpLuma(py.rgb) - SpLuma(ny.rgb));
        float  diff = abs(SpLuma(p0.rgb) - SpLuma(FetchAt(blkCtr, -2).rgb));
        mv += grad * (diff * 0.22 * intensity);

        // Smear across temporal frames when block passes threshold
        if (rnd3 > thresh * 0.75)
        {
            float3 acc = float3(0.0, 0.0, 0.0);
            float  wSum = 0.0;
            [unroll] for (int i = 1; i <= 5; i++)
            {
                float w = 1.0 - (float)i * 0.14;
                float2 suv = saturate(e.uv - mv * (float)i * smearAmt * 1.4);
                acc += FetchAt(suv, -i).rgb * w;
                wSum += w;
            }
            float3 smeared = acc / max(wSum, 1e-4);
            baseCol.rgb = lerp(baseCol.rgb, smeared, saturate(intensity * (0.4 + smearAmt * 0.6)));
        }
    }
    else
    {
        // Fallback for still frames: macroblock displacement + directional smear
        if (rnd3 > thresh * 0.6)
        {
            float2 suv = saturate(e.uv + mv * (1.0 + smearAmt * 2.0));
            float4 mosh = Fetch(suv);
            baseCol.rgb = lerp(baseCol.rgb, mosh.rgb, intensity * (0.5 + 0.5 * smearAmt));
        }
    }

    // YCbCr-style macroblock chroma glitch
    if (chromaG > 0.01 && rnd1 > 0.55 - chromaG * 0.35)
    {
        float2 cOff = float2((rnd2 - 0.5) * 0.06, (rnd3 - 0.5) * 0.04) * chromaG * intensity;
        float3 cShift = Fetch(saturate(e.uv + cOff)).rgb;
        float  y  = SpLuma(baseCol.rgb);
        float  y2 = SpLuma(cShift);
        float3 chroma = cShift - y2.xxx;
        baseCol.rgb = saturate(y.xxx + chroma * (1.0 + chromaG * 0.8));
    }

    return float4(saturate(baseCol.rgb), e.color.a);
}
