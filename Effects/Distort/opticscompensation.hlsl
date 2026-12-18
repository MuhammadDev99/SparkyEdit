// Optics Compensation: Barrel / Pincushion lens distortion & Reverse Lens fisheye pull.
// sparky:frame
//
// values  : x FOV (deg)  y Reverse Lens (0=Off, 1=On)  z Scale (%)  w Edge Mode (0=Clamp, 1=Mirror, 2=Transparent)
// values2 : xy Centre (uv)

float4 OpticsFetch(float2 uv, int edge)
{
    if (edge == 1)
        return Fetch(1.0 - abs(float2(SpMod(uv.x, 2.0), SpMod(uv.y, 2.0)) - 1.0));
    if (edge == 2 && (uv.x < 0.0 || uv.x > 1.0 || uv.y < 0.0 || uv.y > 1.0))
        return float4(0.0, 0.0, 0.0, 0.0);
    return Fetch(saturate(uv));
}

float4 Effect(EffectInput e)
{
    float fov  = clamp(e.values.x, 0.0, 175.0);
    float zoom = max(e.values.z / 100.0, 0.1);
    if (fov < 0.05 && abs(zoom - 1.0) < 0.001)
        return e.color;

    int    rev  = (int)(e.values.y + 0.5);
    int    edge = (int)(e.values.w + 0.5);
    float2 ctr  = e.values2.xy;

    float2 p = (e.uv - ctr) * float2(e.aspect, 1.0) / zoom;
    float  r = length(p);
    float  k = tan(radians(fov) * 0.5);

    float s = 1.0;
    if (r > 1e-5 && k > 1e-5)
    {
        if (rev > 0)
        {
            float rk = r * k * 2.0;
            s = atan(rk) / max(rk, 1e-5);
        }
        else
        {
            float d = min(r * k * 1.4, 1.42);
            s = tan(d) / max(d, 1e-5);
        }
    }

    float2 uv = (p * s) / float2(e.aspect, 1.0) + ctr;
    return OpticsFetch(uv, edge);
}
