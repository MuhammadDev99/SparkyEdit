// CinemaScope Letterbox: theatrical matte bars + vignette + contrast polish.
// values : x Aspect (0..3)   y Bar Opacity (%)   z Vignette (%)   w Contrast (%)
// values2: x Border Soft (%)
// sparky:frame
// sparky:pointwise

float4 Effect(EffectInput e)
{
    int   mode  = clamp((int)(e.values.x + 0.5), 0, 3);
    float barOp = saturate(e.values.y / 100.0);
    float vig   = saturate(e.values.z / 100.0);
    float contr = e.values.w / 100.0;
    float soft  = max(e.values2.x / 100.0, 0.001);

    float targetAspect = (mode == 0) ? 2.39 : (mode == 1) ? 2.00 : (mode == 2) ? 1.85 : 1.3333;
    float curAspect = max(e.aspect, 0.1);

    float mask = 1.0;
    if (targetAspect > curAspect)
    {
        float visibleH = curAspect / targetAspect;
        float barH = 0.5 * (1.0 - visibleH);
        mask = smoothstep(barH - soft, barH + soft, e.uv.y) * (1.0 - smoothstep(1.0 - barH - soft, 1.0 - barH + soft, e.uv.y));
    }
    else
    {
        float visibleW = targetAspect / curAspect;
        float barW = 0.5 * (1.0 - visibleW);
        mask = smoothstep(barW - soft, barW + soft, e.uv.x) * (1.0 - smoothstep(1.0 - barW - soft, 1.0 - barW + soft, e.uv.x));
    }

    float3 col = saturate((e.color.rgb - 0.5) * contr + 0.5);
    col *= SpVignette(e.uv, e.aspect, vig * 0.65, 0.55);
    col *= lerp(1.0, mask, barOp);

    return float4(col, e.color.a);
}
