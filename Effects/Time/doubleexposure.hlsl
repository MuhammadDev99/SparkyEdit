// Double Exposure: filmic screen blend with a time-offset, zoomed ghost frame.
// values : xyzw Ghost Tint
// values2: x Frame Offset (1..8)   y Opacity (%)   z Zoom (%)   w Shift X (%)
// values3: x Shift Y (%)   y Tint Amount (%)
// sparky:time(-8, 0)

float4 Effect(EffectInput e)
{
    if (HasTemporal() < 0.5)
        return e.color;

    int   offF = clamp((int)(e.values2.x + 0.5), 1, 8);
    float op   = saturate(e.values2.y / 100.0);
    float zoom = max(e.values2.z / 100.0, 0.1);
    float2 sh  = float2(e.values2.w, e.values3.x) / 100.0;
    float tintA = saturate(e.values3.y / 100.0);

    float2 guv = saturate((e.uv - 0.5) / zoom + 0.5 - sh);
    float3 ghost = FetchAt(guv, -offF).rgb;
    ghost = lerp(ghost, ghost * e.values.rgb * 1.25, tintA);

    float3 blended = SpBlendScreen(e.color.rgb, ghost * op);
    return float4(saturate(blended), e.color.a);
}
