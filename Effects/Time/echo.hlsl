// Echo: ghost copies of the clip from the frames before this one, fading behind it (motion trails). The ghosts are the clip's SOURCE pictures at earlier frames (FetchAt), not the result of the effects before this one.
// values : xyzw Tint colour (rgb + unused alpha)
// values2: x Echoes (1..6)   y Spacing (frames between ghosts, 1..2)   z Decay (%: the brightness each ghost keeps from the one before)   w Tint amount (%)
// values3: x Mix (%: 0 = a ghost shows where it is brighter than the picture, 100 = its light is added)
// sparky:time(-12, 0)
// The farthest ghost is Echoes x Spacing frames back (at most 12). Without frames (a still) the picture is returned unchanged.

float4 Effect(EffectInput e)
{
    if (HasTemporal() < 0.5)
        return e.color;

    float3 tint  = e.values.rgb;
    int    n     = clamp((int)(e.values2.x + 0.5), 1, 6);
    int    step  = clamp((int)(e.values2.y + 0.5), 1, 2);
    float  decay = e.values2.z / 100.0;
    float  tintA = saturate(e.values2.w / 100.0);
    float  mixA  = saturate(e.values3.x / 100.0);

    float3 outc = e.color.rgb;
    float  w    = 1.0;
    [unroll] for (int i = 1; i <= 6; i++)
    {
        w *= decay;
        float4 g  = FetchAt(e.uv, -i * step);
        float3 gc = lerp(g.rgb, tint * SpLuma(g.rgb) * 1.4, tintA);
        float  k  = (i <= n ? w : 0.0) * g.a;
        float3 behind = lerp(outc, max(outc, gc), k);
        float3 added  = outc + gc * k * 0.6;
        outc = lerp(behind, added, mixA);
    }
    return float4(saturate(outc), e.color.a);
}
