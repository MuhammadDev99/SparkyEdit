// Slit Scan: every row / column / ring / brightness level reads the clip at a different earlier frame, so moving things are bent along time. Reads the clip's SOURCE pictures (FetchAt).
// values : x Direction (0 rows, 1 columns, 2 distance from the centre, 3 brightness)   y Depth (frames back at the strongest delay, 1..12)   z Curve (%: below 50 the delay builds up late)   w Smooth (0 / 1)
// sparky:time(-12, 0)
// Without frames (a still) the picture is returned unchanged.

float4 Effect(EffectInput e)
{
    if (HasTemporal() < 0.5)
        return e.color;

    int   dir    = (int)(e.values.x + 0.5);
    float depth  = clamp(e.values.y, 1.0, 12.0);
    float curve  = saturate(e.values.z / 100.0);
    bool  smooth = e.values.w > 0.5;

    float t;
    if (dir == 0)      t = e.uv.y;
    else if (dir == 1) t = e.uv.x;
    else if (dir == 2) t = saturate(length((e.uv - 0.5) * float2(e.aspect, 1.0)) / (0.5 * length(float2(e.aspect, 1.0))));
    else               t = SpLuma(e.color.rgb);
    t = pow(saturate(t), lerp(3.0, 0.33, curve));   // 50 % is about linear
    float back = t * depth;                          // frames back, 0 .. depth

    float4 c = smooth ? FetchAtLerp(e.uv, -back) : FetchAt(e.uv, -(int)round(back));
    return float4(c.rgb, e.color.a);
}
