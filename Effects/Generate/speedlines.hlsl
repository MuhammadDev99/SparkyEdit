// Anime Speed Lines: radial action needles, horizontal rush streaks, and manga impact.
// sparky:frame
//
// values  : rgba Color
// values2 : x Style (0=Radial, 1=Horizontal, 2=Manga Impact)  y Density (%)  z Inner Clear (%)  w Speed (%)
// values3 : xy Centre (uv)  z Opacity (%)

float4 Effect(EffectInput e)
{
    float op = saturate(e.values3.z / 100.0);
    if (op < 0.002)
        return e.color;

    int    style   = (int)(e.values2.x + 0.5);
    float  density = max(e.values2.y / 100.0, 0.15);
    float  innerR  = saturate(e.values2.z / 100.0) * 0.75;
    float  spd     = max(e.values2.w / 100.0, 0.0);
    float2 ctr     = e.values3.xy;

    float  tStep   = floor(e.time * 24.0 * spd);
    float  lines   = 0.0;

    if (style == 1) // Horizontal Rush
    {
        float yCoord = e.uv.y * 140.0 * density;
        float row    = floor(yCoord);
        float yf     = abs(frac(yCoord) - 0.5) * 2.0;
        float h1     = SpHash12(float2(row, tStep * 0.37));
        float h2     = SpHash12(float2(row + 19.3, tStep * 0.71));
        if (h1 > 0.45)
        {
            float xOff = frac(e.uv.x * (1.5 + h2 * 2.5) - e.time * spd * (2.5 + h1 * 2.0));
            float streak = smoothstep(0.0, 0.15, xOff) * smoothstep(0.85, 0.25, xOff);
            float thick  = smoothstep(0.75, 0.05, yf);
            lines = streak * thick;
        }
    }
    else // Radial Action (0) or Manga Impact (2)
    {
        float2 p   = (e.uv - ctr) * float2(e.aspect, 1.0);
        float  r   = length(p);
        float  ang = atan2(p.y, p.x);

        float  segs = (style == 2 ? 90.0 : 140.0) * density;
        float  sector = floor((ang / 6.2831853 + 0.5) * segs);
        float  af     = abs(frac((ang / 6.2831853 + 0.5) * segs) - 0.5) * 2.0;

        float  h1 = SpHash12(float2(sector, tStep * 0.29));
        float  h2 = SpHash12(float2(sector + 41.1, tStep * 0.63));

        float  thresh = (style == 2) ? 0.42 : 0.52;
        if (h1 > thresh)
        {
            float rStart = innerR * (0.65 + h2 * 0.65);
            float rMask  = smoothstep(rStart, rStart + 0.18, r);
            float width  = (style == 2) ? lerp(0.55, 0.95, rMask) : lerp(0.25, 0.75, rMask);
            lines = smoothstep(width, 0.05, af) * rMask;
        }
    }

    float3 outc = lerp(e.color.rgb, e.values.rgb, saturate(lines * op));
    return float4(outc, e.color.a);
}
