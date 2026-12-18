// Analog Chroma Bleed: NTSC YIQ horizontal chroma smear + phase shift.
// values : x Smear (%)   y Phase Shift (%)   z Saturation (%)   w Luma Sharp (%)
// values2: x Mix (%)
// sparky:frame

float4 Effect(EffectInput e)
{
    float smear  = (e.values.x / 100.0) * 0.018;
    float shift  = (e.values.y / 100.0) * 0.012;
    float sat    = e.values.z / 100.0;
    float sharp  = saturate(e.values.w / 100.0);
    float mixAmt = saturate(e.values2.x / 100.0);

    float3 sharpCol = e.color.rgb;
    float  y = SpLuma(sharpCol);

    float3 chromaSum = float3(0.0, 0.0, 0.0);
    [unroll] for (int i = -3; i <= 3; i++)
    {
        float2 uv = saturate(e.uv + float2(shift + (float)i * smear * 0.3, 0.0));
        float3 s  = Fetch(uv).rgb;
        chromaSum += (s - SpLuma(s));
    }
    float3 chroma = (chromaSum / 7.0) * sat;
    float3 ntsc = saturate(y + chroma);
    ntsc = lerp(Fetch(saturate(e.uv + float2(shift, 0.0))).rgb, ntsc, sharp);

    return float4(lerp(sharpCol, ntsc, mixAmt), e.color.a);
}
