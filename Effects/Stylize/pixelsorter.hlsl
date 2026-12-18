// Pixel Sorter: segment-aligned 1D thresholded pixel sorting along any angle.
// sparky:frame
//
// values  : x Threshold Low (%)  y Threshold High (%)  z Length (%)  w Angle (deg)
// values2 : x Sort By (0=Luma, 1=Hue, 2=Sat)  y Direction (0=Brightest First, 1=Darkest First)  z Randomness (%)  w Mix (%)

float SortKey(float3 c, int sortBy)
{
    if (sortBy == 0)
        return SpLuma(c);
    float mx = max(c.r, max(c.g, c.b));
    float mn = min(c.r, min(c.g, c.b));
    float d  = mx - mn;
    if (sortBy == 2)
        return mx > 1e-4 ? d / mx : 0.0;
    if (d < 1e-4)
        return 0.0;
    float h = 0.0;
    if (mx == c.r)      h = (c.g - c.b) / d + (c.g < c.b ? 6.0 : 0.0);
    else if (mx == c.g) h = (c.b - c.r) / d + 2.0;
    else                h = (c.r - c.g) / d + 4.0;
    return h / 6.0;
}

float4 Effect(EffectInput e)
{
    float lenPct = saturate(e.values.z / 100.0);
    float mixA   = saturate(e.values2.w / 100.0);
    if (lenPct < 0.005 || mixA < 0.005)
        return e.color;

    float tLo    = saturate(e.values.x / 100.0);
    float tHi    = saturate(e.values.y / 100.0);
    float lo     = min(tLo, tHi);
    float hi     = max(lo + 0.01, max(tLo, tHi));
    float ang    = radians(e.values.w);
    int   sortBy = (int)(e.values2.x + 0.5);
    int   dirRev = (int)(e.values2.y + 0.5);
    float rndAmt = saturate(e.values2.z / 100.0);

    float centerKey = SortKey(e.color.rgb, sortBy);
    if (centerKey < lo || centerKey > hi)
        return e.color;

    float2 dir  = float2(cos(ang), sin(ang));
    float2 perp = float2(-dir.y, dir.x);
    float2 p    = e.uv * float2(e.aspect, 1.0);

    float along  = dot(p, dir);
    float across = dot(p, perp);
    float colId  = floor(across * 420.0);

    float h1     = SpHash12(float2(colId, 13.7));
    float h2     = SpHash12(float2(colId, 47.3));
    float segLen = max(lenPct * 0.38 * lerp(1.0, 0.35 + h1 * 1.3, rndAmt), 0.01);
    float phase  = h2 * segLen * rndAmt;

    float segStart = floor((along + phase) / segLen) * segLen - phase;
    float t        = saturate((along - segStart) / segLen);

    float2 uvDir = float2(dir.x / max(e.aspect, 0.1), dir.y);

    const int N = 24;
    float minK = centerKey;
    float maxK = centerKey;

    [unroll] for (int i = 0; i < N; i++)
    {
        float  u = (float)i / (float)(N - 1);
        float2 suv = saturate(e.uv + uvDir * ((u - t) * segLen));
        float4 c = Fetch(suv);
        float  k = SortKey(c.rgb, sortBy);
        if (k >= lo && k <= hi)
        {
            minK = min(minK, k);
            maxK = max(maxK, k);
        }
    }

    float targetKey = (dirRev == 0) ? lerp(maxK, minK, t) : lerp(minK, maxK, t);

    float4 bestCol  = e.color;
    float  bestDiff = abs(centerKey - targetKey);

    [unroll] for (int j = 0; j < N; j++)
    {
        float  u = (float)j / (float)(N - 1);
        float2 suv = saturate(e.uv + uvDir * ((u - t) * segLen));
        float4 c = Fetch(suv);
        float  k = SortKey(c.rgb, sortBy);
        if (k >= lo && k <= hi)
        {
            float d = abs(k - targetKey);
            if (d < bestDiff)
            {
                bestDiff = d;
                bestCol = c;
            }
        }
    }

    return lerp(e.color, bestCol, mixA);
}
