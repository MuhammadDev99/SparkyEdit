// Fluted & Prism Glass: architectural ribbed/prism optical glass over the canvas backdrop.
// values : xyzw Tint
// values2: x Style (0=Fluted, 1=Prism, 2=Diamond)   y Rib Count   z Angle (deg)   w Refraction (%)
// values3: x Dispersion (%)   y Frost Blur (%)   z Specular (%)   w Tint Amount (%)
// sparky:backdrop
// sparky:backdrop-reach 18

float4 Effect(EffectInput e)
{
    if (HasBackdrop() < 0.5)
        return e.color;

    int   style   = clamp((int)(e.values2.x + 0.5), 0, 2);
    float count   = max(e.values2.y, 2.0);
    float ang     = radians(e.values2.z);
    float refr    = (e.values2.w / 100.0) * 0.045;
    float disp    = saturate(e.values3.x / 100.0) * 0.35;
    float blur    = e.values3.y / 100.0;
    float specAmt = saturate(e.values3.z / 100.0);
    float tintAmt = saturate(e.values3.w / 100.0);

    float2 p = SpRotate(SpCentered(e.uv, e.aspect), ang) * count;
    float2 n = float2(0.0, 0.0);
    float  ridge = 0.0;

    if (style == 0)
    {
        // Cylindrical fluted ribs
        float x = frac(p.x) * 2.0 - 1.0;
        n = float2(x, 0.0);
        ridge = pow(abs(x), 4.0);
    }
    else if (style == 1)
    {
        // Sawtooth prism facets
        float f = frac(p.x);
        n = float2(f - 0.5, 0.15 * sin(f * 6.28318));
        ridge = pow(1.0 - abs(f * 2.0 - 1.0), 6.0);
    }
    else
    {
        // Diamond bevel grid
        float2 f = frac(p) * 2.0 - 1.0;
        n = (abs(f.x) > abs(f.y)) ? float2(sign(f.x) * 0.85, f.y * 0.25) : float2(f.x * 0.25, sign(f.y) * 0.85);
        ridge = pow(max(abs(f.x), abs(f.y)), 5.0);
    }

    float2 worldN = SpRotate(n, -ang);
    float2 aspectScale = float2(1.0 / max(e.aspect, 0.1), 1.0);
    float2 off = worldN * refr * aspectScale;

    float r = FetchBackdropBlur(e.uv + off * (1.0 + disp), blur).r;
    float g = FetchBackdropBlur(e.uv + off,                blur).g;
    float b = FetchBackdropBlur(e.uv + off * (1.0 - disp), blur).b;
    float3 glass = float3(r, g, b);

    glass = lerp(glass, glass * e.values.rgb * 1.1 + e.values.rgb * 0.1, tintAmt);

    float light = saturate(dot(normalize(float3(worldN, 0.7)), normalize(float3(-0.5, -0.7, 0.5))));
    float spec  = (pow(light, 6.0) * 0.45 + ridge * 0.35) * specAmt;
    glass += spec;

    return float4(saturate(glass), e.color.a);
}
