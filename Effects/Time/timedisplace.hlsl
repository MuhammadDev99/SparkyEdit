// Time Displace: each part of the picture shows a different earlier moment, chosen by a drifting noise field. Reads the clip's SOURCE pictures (FetchAt).
// values : x Amount (frames back at the noise maximum, 1..12)   y Scale (patches across the picture height)   z Speed (%)   w Soften (0 / 1: blend neighbouring frames)
// values2: x Mix (%)
// sparky:time(-12, 0)
// Without frames (a still) the picture is returned unchanged.

float4 Effect(EffectInput e)
{
    if (HasTemporal() < 0.5)
        return e.color;

    float amount = clamp(e.values.x, 1.0, 12.0);
    float scale  = e.values.y;
    float speed  = e.values.z / 100.0;
    bool  soft   = e.values.w > 0.5;
    float mixA   = saturate(e.values2.x / 100.0);

    float2 p    = float2(e.uv.x * e.aspect, e.uv.y) * scale;
    float  n    = SpFbm(float3(p, e.time * speed), 3) * 0.5 + 0.5;
    float  back = saturate(n) * amount;

    float4 c = soft ? FetchAtLerp(e.uv, -back) : FetchAt(e.uv, -(int)round(back));
    return float4(lerp(e.color.rgb, c.rgb, mixA), e.color.a);
}
