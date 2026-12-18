// Displacement Map: warps UVs by Layer Below (backdrop), Self, Fractal Waves, or Radial Ripple.
// sparky:frame
// sparky:backdrop
//
// values  : x Map Source (0..3)  y Horizontal (%)  z Vertical (%)  w Map Scale
// values2 : x Speed (%)  y Chromatic (%)  z Edge Mode (0=Clamp, 1=Mirror, 2=Transparent)

float2 DispSampleOffset(EffectInput e)
{
    int src = (int)(e.values.x + 0.5);
    if (src == 0 && HasBackdrop() > 0.5)
    {
        float3 b = FetchBackdrop(e.uv).rgb;
        return float2(b.r - 0.5, b.g - 0.5) * 2.0;
    }
    if (src <= 1)
    {
        float3 s = e.color.rgb;
        return float2(s.r - 0.5, s.g - 0.5) * 2.0;
    }
    float scale = max(e.values.w, 0.2);
    float spd   = max(e.values2.x / 100.0, 0.0) * 0.6;
    float2 p    = SpCentered(e.uv, e.aspect);
    if (src == 2)
    {
        float nx = SpFbm(p * scale + float2(e.time * spd, 0.0), 4) - 0.5;
        float ny = SpFbm(p * scale + float2(7.3, -e.time * spd), 4) - 0.5;
        return float2(nx, ny) * 2.0;
    }
    float r = length(p);
    float w = sin(r * scale * 8.0 - e.time * spd * 12.0);
    float2 dir = r > 0.0001 ? p / r : float2(0.0, 0.0);
    return dir * w;
}

float4 DispFetch(float2 uv, int edge)
{
    if (edge == 1)
        return Fetch(1.0 - abs(float2(SpMod(uv.x, 2.0), SpMod(uv.y, 2.0)) - 1.0));
    if (edge == 2 && (uv.x < 0.0 || uv.x > 1.0 || uv.y < 0.0 || uv.y > 1.0))
        return float4(0.0, 0.0, 0.0, 0.0);
    return Fetch(saturate(uv));
}

float4 Effect(EffectInput e)
{
    float2 amp  = float2(e.values.y, e.values.z) / 100.0;
    float2 d    = DispSampleOffset(e) * amp;
    d.y *= e.aspect;
    int    edge = (int)(e.values2.z + 0.5);
    float  chr  = saturate(e.values2.y / 100.0) * 0.25;

    float2 q = e.uv + d;
    if (chr < 0.001)
        return DispFetch(q, edge);

    float4 sr = DispFetch(q + d * chr, edge);
    float4 sg = DispFetch(q, edge);
    float4 sb = DispFetch(q - d * chr, edge);
    return float4(sr.r, sg.g, sb.b, sg.a);
}
