// Temporal RGB Phase Delay: samples R, G, B at 0, -Stride, -2*Stride frames.
// values : x Stride (1..3)   y Intensity (%)   z Saturation (%)   w Channel Order (0..2)
// sparky:time(-6, 0)

float4 Effect(EffectInput e)
{
    if (HasTemporal() < 0.5)
        return e.color;

    int   stride = clamp((int)(e.values.x + 0.5), 1, 3);
    float inten  = saturate(e.values.y / 100.0);
    float sat    = e.values.z / 100.0;
    int   order  = clamp((int)(e.values.w + 0.5), 0, 2);

    float3 f0 = e.color.rgb;
    float3 f1 = FetchAt(e.uv, -stride).rgb;
    float3 f2 = FetchAt(e.uv, -2 * stride).rgb;

    float3 delayed = (order == 0) ? float3(f0.r, f1.g, f2.b) :
                     (order == 1) ? float3(f2.r, f1.g, f0.b) :
                                    float3(f1.r, f0.g, f2.b);

    delayed = SpSaturation(delayed, sat);
    return float4(lerp(f0, saturate(delayed), inten), e.color.a);
}
