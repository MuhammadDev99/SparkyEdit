// Stained Glass Mosaic: Voronoi crystal facets with leaded borders and 3D bevels.
// values : xyzw Border Color
// values2: x Cell Size   y Border Width (%)   z Bevel (%)   w Jitter (%)
// values3: x Animate (%)   y Saturation (%)   z Mix (%)
// sparky:frame

float4 Effect(EffectInput e)
{
    float scale  = max(e.values2.x, 4.0);
    float bWidth = saturate(e.values2.y / 100.0) * 0.35;
    float bevel  = saturate(e.values2.z / 100.0);
    float jitter = saturate(e.values2.w / 100.0);
    float anim   = (e.values3.x / 100.0) * 1.5;
    float sat    = e.values3.y / 100.0;
    float mixAmt = saturate(e.values3.z / 100.0);

    float2 p = float2(e.uv.x * e.aspect, e.uv.y) * scale;
    float2 n = floor(p);
    float2 f = frac(p);

    float  d1 = 8.0, d2 = 8.0;
    float2 bestSite = float2(0.0, 0.0);
    float2 bestVec  = float2(0.0, 0.0);

    [unroll] for (int j = -1; j <= 1; j++)
    {
        [unroll] for (int i = -1; i <= 1; i++)
        {
            float2 g = float2((float)i, (float)j);
            float2 cellId = n + g;
            float2 rnd = SpHash22(cellId);
            float2 o = 0.5 + jitter * 0.45 * sin(e.time * anim + 6.28318 * rnd);
            float2 r = g + o - f;
            float  d = dot(r, r);
            if (d < d1)
            {
                d2 = d1;
                d1 = d;
                bestSite = cellId + o;
                bestVec  = r;
            }
            else if (d < d2)
            {
                d2 = d;
            }
        }
    }

    float edgeDist = sqrt(d2) - sqrt(d1);
    float2 sampleUv = saturate(float2(bestSite.x / (scale * max(e.aspect, 0.1)), bestSite.y / scale));
    float3 glassCol = SpSaturation(Fetch(sampleUv).rgb, sat);

    // 3D facet bevel highlight
    float2 grad = normalize(bestVec + 1e-4);
    float  lit  = saturate(dot(grad, normalize(float2(-0.6, -0.7)))) * bevel * 0.35;
    glassCol = saturate(glassCol + lit);

    float lead = 1.0 - smoothstep(bWidth * 0.6, bWidth + 0.025, edgeDist);
    float3 outRgb = lerp(glassCol, e.values.rgb, lead);

    return float4(lerp(e.color.rgb, outRgb, mixAmt), e.color.a);
}
