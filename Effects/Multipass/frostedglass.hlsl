// Frosted Glass: the picture seen through a sheet of frosted glass: a soft multi scale blur, bent by a fine noise normal (refraction) with a faint light sheen. MULTI PASS (Stage 06): the blur is made at a quarter
// of the size, the final pass reads the sharp picture and the blur and refracts the lookup of the blur with the noise.
// values : x Frost (% blur size)   y Refraction (% of the picture)   z Grain size (%)   w Sheen (%)
// sparky:multipass

float4 Blur(EffectInput e)
{
    float2 r = float2(e.values.x / 100.0 / max(e.aspect, 0.1), e.values.x / 100.0);
    float3 s = float3(0.0, 0.0, 0.0);
    float  a = 0.0;
    [unroll] for (int i = 0; i < 24; i++)
    {
        float  t   = ((float)i + 0.5) / 24.0;
        float  ang = (float)i * 2.39996323;
        float2 off = float2(cos(ang), sin(ang)) * sqrt(t) * r;
        float4 p   = FetchPremul(e.uv + off);
        s += p.rgb;
        a += p.a;
    }
    return float4(s / 24.0, a / 24.0);
}

float2 FrostNormal(float2 uv, float aspect, float size)
{
    float2 p = float2(uv.x * aspect, uv.y) * (60.0 / max(size, 1.0)) * 10.0;
    float  n0 = SpPerlin(p);
    float  nx = SpPerlin(p + float2(7.3, 1.1));
    return float2(n0, nx);
}

float4 Final(EffectInput e)
{
    float2 n     = FrostNormal(e.uv, e.aspect, e.values.z);
    float2 shift = n * (e.values.y / 100.0) * float2(1.0 / max(e.aspect, 0.1), 1.0);
    float4 b     = FetchPass(SPARKY_PASS_BLUR, e.uv + shift);
    float  sheen = saturate(0.5 + 0.5 * (n.x - n.y)) * (e.values.w / 100.0) * 0.25;
    return float4(saturate(b.rgb + sheen), b.a);
}
