// Refract Title: the layer's shape (text, logo, PNG) is a lens over what is UNDER it. The lens normal comes from the shape's own alpha: eight taps on a ring of the lens thickness give a smooth height field
// whose gradient pushes the backdrop lookup (like a thick glass letter), once per colour channel with a growing push for a little dispersion. The shape's own colour is not used.
// values : xyzw Tint colour (rgb + unused alpha)
// values2: x Bend (% of the strongest push; 100 = 10 % of the picture height)   y Thickness (% of the picture height: the ring radius)   z Dispersion (%)   w Tint amount (%)
// values3: x Shine (%)
// sparky:backdrop
// sparky:backdrop-reach 12

float4 Effect(EffectInput e)
{
    if (HasBackdrop() < 0.5)
        return e.color;

    float3 tint  = e.values.rgb;
    float  bend  = e.values2.x / 100.0 * 0.10;
    float  th    = max(e.values2.y / 100.0, 0.002);
    float  disp  = e.values2.z / 100.0;
    float  tintA = saturate(e.values2.w / 100.0);
    float  shine = e.values3.x / 100.0;

    float2 r    = float2(th / max(e.aspect, 0.1), th);
    float2 n    = float2(0.0, 0.0);   // points into the shape
    float  mean = 0.0;
    [unroll] for (int i = 0; i < 8; i++)
    {
        float  ang = 6.2831853 * ((float)i + 0.5) / 8.0;
        float2 dir = float2(cos(ang), sin(ang));
        float  a   = Fetch(e.uv + dir * r).a;
        n    += dir * a;
        mean += a;
    }
    n    /= 4.0;                       // roughly -1..1
    mean /= 8.0;
    float  inside = e.color.a;
    float  lens   = saturate(length(n)) * inside;                       // 0 in the flat middle of a thick letter, 1 at its edge
    float2 push   = -n * bend * float2(1.0 / max(e.aspect, 0.1), 1.0);  // the lens pulls the picture from the outside toward the edge

    float3 c;
    c.r = FetchBackdrop(e.uv + push * (1.0 - 0.6 * disp)).r;
    c.g = FetchBackdrop(e.uv + push).g;
    c.b = FetchBackdrop(e.uv + push * (1.0 + 0.6 * disp)).b;
    c = lerp(c, tint * SpLuma(c) * 1.1 + tint * 0.1, tintA);

    float2 outward = -n / max(length(n), 1e-4);
    float  facing  = saturate(dot(outward, normalize(float2(-0.6, -0.8))) * 0.5 + 0.5);
    c += shine * lens * (0.2 + 0.8 * facing * facing) * 0.55;

    return float4(saturate(c), inside);
}
