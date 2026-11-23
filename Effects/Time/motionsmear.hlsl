// Motion Smear: an average of the clip's previous frames, each weighted by how different it is from the current picture, so only what moves is smeared. Reads the clip's SOURCE pictures (FetchAt).
// values : x Length (frames back, 1..8)   y Sensitivity (%: how little difference already counts as motion)   z Strength (%)
// sparky:time(-8, 0)
// Without frames (a still) the picture is returned unchanged.

float4 Effect(EffectInput e)
{
    if (HasTemporal() < 0.5)
        return e.color;

    int   n    = clamp((int)(e.values.x + 0.5), 1, 8);
    float sens = lerp(2.0, 14.0, saturate(e.values.y / 100.0));
    float str  = saturate(e.values.z / 100.0);

    float4 now  = FetchAt(e.uv, 0);
    float3 sum  = now.rgb;
    float  wsum = 1.0;
    [unroll] for (int i = 1; i <= 8; i++)
    {
        float4 g    = FetchAt(e.uv, -i);
        float  diff = dot(abs(g.rgb - now.rgb), float3(0.3333, 0.3333, 0.3333));
        float  w    = (i <= n ? 1.0 : 0.0) * saturate(diff * sens) * (1.0 - (float)(i - 1) / 9.0);
        sum  += g.rgb * w;
        wsum += w;
    }
    return float4(lerp(e.color.rgb, sum / wsum, str), e.color.a);
}
