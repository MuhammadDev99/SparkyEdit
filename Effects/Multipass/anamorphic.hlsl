// Anamorphic Streaks: horizontal blue streaks that run out of the bright spots, like the flare of an anamorphic cinema lens. MULTI PASS (Stage 06): the highlights are cut at half size, smeared sideways twice at a quarter
// of the size (a long 1D blur, two steps), tinted, and added to the picture in linear light with a faint ghost mirrored across the centre.
// values : x Threshold (%)   y Streak length (% of the picture width)   z Intensity (%)   w Ghost (%)
// values2: xyz Tint (rgb)
// sparky:multipass

float4 Bright(EffectInput e)
{
    float2 h = 0.5 * PassTexel();
    float3 s = float3(0.0, 0.0, 0.0);
    float  w = 0.0;
    [unroll] for (int i = 0; i < 4; i++)
    {
        float2 o  = float2((i & 1) ? h.x : -h.x, (i & 2) ? h.y : -h.y);
        float3 c  = SpSrgbToLinear(max(FetchPremul(e.uv + o).rgb, 0.0));
        float  k  = SpKarisWeight(c);
        s += c * k;
        w += k;
    }
    float3 m  = s / w;
    float  br = max(m.r, max(m.g, m.b));
    float  t  = e.values.x / 100.0;
    return float4(m * saturate((br - t) / max(1.0 - t, 0.05)), 1.0);
}

// one horizontal blur step; the same function for both streak passes, the second one reaches twice as far
float4 Streak(EffectInput e)
{
    float len  = max(e.values.y / 100.0, 0.01);
    float stp = len / 20.0;
    float3 s   = float3(0.0, 0.0, 0.0);
    float  tw  = 0.0;
    [unroll] for (int i = -10; i <= 10; i++)
    {
        float w = exp(-0.5 * (float)(i * i) / 36.0);
        s += Fetch(e.uv + float2((float)i * stp, 0.0)).rgb * w;
        tw += w;
    }
    return float4(s / tw, 1.0);
}

float4 Final(EffectInput e)
{
    float3 streak = FetchPass(SPARKY_PASS_STREAK2, e.uv).rgb;
    float3 ghost  = FetchPass(SPARKY_PASS_STREAK2, float2(1.0 - e.uv.x, e.uv.y)).rgb * (e.values.w / 100.0);
    float3 add    = (streak * 4.0 + ghost) * (e.values.z / 100.0) * e.values2.rgb;
    float3 c      = SpSrgbToLinear(max(e.color.rgb, 0.0)) + add * e.color.a;
    c             = c / (1.0 + max(c - 0.8, 0.0)); // soft shoulder
    float3 rgb    = SpLinearToSrgb(c);
    rgb           = SpDither8(rgb, SpUvToPixel(e.uv, e.aspect, 1080.0));
    return float4(rgb, e.color.a);
}
