// Polar Coordinates: Rect <-> Polar warp with smooth interpolation, rotation, and mirrored edge wrap.
// sparky:frame
//
// values  : x Interpolation (%)  y Mode (0=Rect->Polar, 1=Polar->Rect)  z Rotation (deg)  w Zoom (%)
// values2 : xy Centre (uv)

float4 Effect(EffectInput e)
{
    float amt  = saturate(e.values.x / 100.0);
    if (amt < 0.001)
        return e.color;

    int    mode = (int)(e.values.y + 0.5);
    float  rot  = radians(e.values.z);
    float  zoom = max(e.values.w / 100.0, 0.1);
    float2 ctr  = e.values2.xy;

    float2 mapped;
    if (mode == 0) // Rect to Polar
    {
        float2 p   = (e.uv - ctr) * float2(e.aspect, 1.0) / zoom;
        float2 pol = SpPolar(p);
        float  u   = frac((pol.y + rot) / 6.2831853 + 0.5);
        float  v   = pol.x * 2.0;
        mapped = float2(u, v);
    }
    else // Polar to Rect
    {
        float ang = (e.uv.x - 0.5) * 6.2831853 - rot;
        float rad = e.uv.y * 0.5 / zoom;
        float2 p  = float2(cos(ang), sin(ang)) * rad;
        mapped = p / float2(e.aspect, 1.0) + ctr;
    }

    float2 uv = lerp(e.uv, mapped, amt);
    float2 q  = 1.0 - abs(float2(SpMod(uv.x, 2.0), SpMod(uv.y, 2.0)) - 1.0);
    return Fetch(q);
}
