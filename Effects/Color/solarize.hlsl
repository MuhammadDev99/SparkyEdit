// Darkroom Solarize: Sabattier tone folding.
// values : x Threshold (%)   y Intensity (%)   z Color Mode (0..2)   w Contrast (%)
// values2: xyzw Tint
// sparky:pointwise

float4 Effect(EffectInput e)
{
    float thr   = clamp(e.values.x / 100.0, 0.02, 0.98);
    float inten = saturate(e.values.y / 100.0);
    int   mode  = clamp((int)(e.values.z + 0.5), 0, 2);
    float contr = e.values.w / 100.0;

    float3 src = e.color.rgb;
    float3 sol = float3(
        (src.r > thr) ? (1.0 - (src.r - thr) / max(1.0 - thr, 0.01)) : (src.r / max(thr, 0.01)),
        (src.g > thr) ? (1.0 - (src.g - thr) / max(1.0 - thr, 0.01)) : (src.g / max(thr, 0.01)),
        (src.b > thr) ? (1.0 - (src.b - thr) / max(1.0 - thr, 0.01)) : (src.b / max(thr, 0.01))
    );
    sol = saturate((sol - 0.5) * contr + 0.5);

    if (mode == 1)
    {
        float l = SpLuma(sol);
        sol = l.xxx;
    }
    else if (mode == 2)
    {
        float l = SpLuma(sol);
        sol = lerp(float3(0.05, 0.04, 0.08), e.values2.rgb, l);
    }

    return float4(lerp(src, sol, inten), e.color.a);
}
