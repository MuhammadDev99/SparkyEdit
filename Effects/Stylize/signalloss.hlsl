// Broadcast Signal Loss: sync tears, static snow bursts, SMPTE color-bar slivers, roll.
// values : x Intensity (%)   y Tear Amount (%)   z Static Snow (%)   w Color Bars (%)
// values2: x Speed (%)       y Roll (%)
// sparky:frame

float4 Effect(EffectInput e)
{
    float inten = saturate(e.values.x / 100.0);
    float tear  = saturate(e.values.y / 100.0);
    float snow  = saturate(e.values.z / 100.0);
    float bars  = saturate(e.values.w / 100.0);
    float spd   = e.values2.x / 100.0;
    float roll  = saturate(e.values2.y / 100.0);

    float t = floor(e.time * 24.0 * spd);
    float yRoll = frac(e.uv.y + e.time * roll * 0.45 * step(0.01, roll));
    float band = floor(yRoll * 32.0);
    float bRnd = SpHash12(float2(band, t));

    float tearBurst = step(1.0 - 0.35 * tear, bRnd);
    float xShift = (SpHash12(float2(band + 9.1, t)) - 0.5) * 0.14 * tearBurst * inten;

    float2 uv = float2(frac(e.uv.x + xShift), yRoll);
    float3 col = Fetch(saturate(uv)).rgb;

    // SMPTE interference slivers
    float barMask = step(1.0 - 0.18 * bars, SpHash12(float2(band * 2.1, t + 5.0))) * inten;
    float barIdx  = floor(frac(e.uv.x * 7.0) * 7.0);
    float3 smpte  = SpPalette(barIdx / 7.0, float3(0.5, 0.5, 0.5), float3(0.5, 0.5, 0.5), float3(1.0, 1.0, 1.0), float3(0.0, 0.33, 0.67));
    col = lerp(col, smpte, barMask * 0.8);

    // Static snow burst
    float snowGrain = SpIgn(SpUvToPixel(e.uv, e.aspect, 1080.0) + t * 23.0);
    float snowMask  = saturate(snow * 0.45 + tearBurst * snow * 0.55) * inten;
    col = lerp(col, snowGrain.xxx, snowMask * 0.65);

    return float4(saturate(col), e.color.a);
}
