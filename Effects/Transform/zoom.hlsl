// sparky:cuts
// sparky:frame
// Zoom: scales the picture around an adjustable focal offset and configurable edge handling.
// Offset X/Y (-100%..100%) maps to the zoom pivot (0..1) so zooming in stays within frame bounds.
//
// values : x Zoom (%)  y Offset X (%)  z Offset Y (%)  w Edge Mode (0=Transparent, 1=Mirror, 2=Clamp, 3=Wrap)

float4 Effect(EffectInput e)
{
    float zoom = max(e.values.x / 100.0, 0.01);
    float2 pivot = 0.5 + float2(e.values.y, e.values.z) / 200.0;
    int mode = (int)(e.values.w + 0.5);

    float2 uv = (e.uv - pivot) / zoom + pivot;
    float2 fw = max(fwidth(uv), float2(1e-5, 1e-5));

    if (abs(zoom - 1.0) < 0.0001)
        return e.color;

    if (mode == 1)
    {
        float2 q = 1.0 - abs(float2(SpMod(uv.x, 2.0), SpMod(uv.y, 2.0)) - 1.0);
        return Fetch(q);
    }
    if (mode == 2)
    {
        return Fetch(saturate(uv));
    }
    if (mode == 3)
    {
        return Fetch(frac(uv));
    }

    float2 edge = smoothstep(0.0, fw, uv) * smoothstep(0.0, fw, 1.0 - uv);
    float mask = edge.x * edge.y;
    float4 s = Fetch(saturate(uv));
    return mask > 0.0 ? float4(s.rgb, s.a * mask) : float4(0.0, 0.0, 0.0, 0.0);
}
