// Matte Choker / Roughen Edges: alpha choke/expand, feathering, and fractal edge roughening.
// sparky:cuts
//
// values  : x Choke/Expand (%)  y Feather (%)  z Roughness (%)  w Scale
// values2 : x Evolution (%)

float4 Effect(EffectInput e)
{
    float choke  = clamp(e.values.x / 100.0, -1.0, 1.0);
    float feath  = saturate(e.values.y / 100.0);
    float rough  = saturate(e.values.z / 100.0);
    float scale  = max(e.values.w, 1.0);
    float t      = e.time * max(e.values2.x / 100.0, 0.0) * 0.5;

    float rad    = (0.002 + 0.012 * abs(choke) + 0.008 * feath);
    float2 o     = float2(rad, rad * e.aspect);
    float minA   = e.color.a;
    float maxA   = e.color.a;
    float avgA   = e.color.a;

    [unroll]
    for (int i = 0; i < 8; i++)
    {
        float ang = (float)i * 0.78539816;
        float a   = Fetch(saturate(e.uv + float2(cos(ang), sin(ang)) * o)).a;
        minA = min(minA, a);
        maxA = max(maxA, a);
        avgA += a;
    }
    avgA /= 9.0;

    float baseA = choke < 0.0 ? lerp(avgA, minA, -choke) : lerp(avgA, maxA, choke);
    float n     = SpFbm(SpCentered(e.uv, e.aspect) * scale + float2(t, -t * 0.7), 3) - 0.5;
    float shifted = baseA + n * rough * 0.85;
    float soft  = max(0.02, feath * 0.48);
    float outA  = smoothstep(0.5 - soft, 0.5 + soft, shifted);

    return float4(e.color.rgb, outA);
}
