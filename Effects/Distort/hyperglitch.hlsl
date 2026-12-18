// Hyper Glitch Engine: macroblock shift + scanline slicing + RGB tearing.
// values : x Intensity (%)   y Block Shift (%)   z Slice Tear (%)   w RGB Split (%)
// values2: x Speed (%)       y Invert Flicker (%)
// sparky:frame

float4 Effect(EffectInput e)
{
    float inten  = saturate(e.values.x / 100.0);
    float blockA = saturate(e.values.y / 100.0);
    float sliceA = saturate(e.values.z / 100.0);
    float rgbA   = (e.values.w / 100.0) * 0.035;
    float spd    = e.values2.x / 100.0;
    float invF   = saturate(e.values2.y / 100.0);

    float t = floor(e.time * 20.0 * spd);
    float burst = step(0.35, SpHash11(t * 1.73));

    // Macroblock displacement
    float2 blk = floor(e.uv * float2(12.0, 9.0));
    float  bRnd = SpHash12(blk + t * 3.1);
    float  bActive = step(1.0 - 0.35 * blockA, bRnd) * burst * inten;
    float  bShift  = (SpHash12(blk + 7.7 + t) - 0.5) * 0.14 * bActive;

    // Fine scanline slices
    float  row = floor(e.uv.y * 90.0);
    float  sRnd = SpHash12(float2(row, t * 5.3));
    float  sActive = step(1.0 - 0.25 * sliceA, sRnd) * burst * inten;
    float  sShift  = (sRnd - 0.5) * 0.12 * sActive;

    float2 uv = float2(frac(e.uv.x + bShift + sShift), e.uv.y);
    float  split = rgbA * inten * (0.4 + 0.9 * burst);

    float3 col = float3(
        Fetch(saturate(uv + float2( split, 0.0))).r,
        Fetch(saturate(uv)).g,
        Fetch(saturate(uv - float2( split, 0.0))).b
    );

    float invMask = step(1.0 - 0.12 * invF, bRnd) * burst * inten;
    col = lerp(col, 1.0 - col, invMask);

    return float4(col, e.color.a);
}
