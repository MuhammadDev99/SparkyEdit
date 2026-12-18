// 3D Cyber Plexus Web: animated glowing nodes & connected wireframe edges.
// values : xyzw Web Color
// values2: x Density   y Speed (%)   z Line Width (%)   w Node Size (%)
// values3: x Intensity (%)   y Background (%)
// sparky:frame
// sparky:pointwise

float2 PlexusPoint(float2 cell, float t)
{
    float2 rnd = SpHash22(cell);
    return cell + 0.5 + 0.38 * sin(t + 6.28318 * rnd);
}

float4 Effect(EffectInput e)
{
    float dens  = max(e.values2.x, 2.0);
    float spd   = e.values2.y / 100.0;
    float lWid  = lerp(0.015, 0.065, saturate(e.values2.z / 100.0));
    float nSize = lerp(0.03, 0.14, saturate(e.values2.w / 100.0));
    float inten = e.values3.x / 100.0;
    float bgAmt = saturate(e.values3.y / 100.0);

    float t = e.time * spd * 1.1;
    float2 p = float2(e.uv.x * e.aspect, e.uv.y) * dens;
    float2 id = floor(p);

    float2 pts[9];
    [unroll] for (int j = -1; j <= 1; j++)
    {
        [unroll] for (int i = -1; i <= 1; i++)
        {
            pts[(j + 1) * 3 + (i + 1)] = PlexusPoint(id + float2((float)i, (float)j), t);
        }
    }

    float energy = 0.0;
    [unroll] for (int a = 0; a < 9; a++)
    {
        float dNode = length(p - pts[a]);
        energy += exp(-(dNode * dNode) / (nSize * nSize * 0.45)) * 1.1;
        [unroll] for (int b = a + 1; b < 9; b++)
        {
            float distAB = length(pts[a] - pts[b]);
            float fade = 1.0 - smoothstep(0.65, 1.45, distAB);
            if (fade > 0.01)
            {
                float dSeg = SpSdSegment(p, pts[a], pts[b]);
                energy += (1.0 - smoothstep(0.0, lWid, dSeg)) * fade * 0.65;
            }
        }
    }

    float3 web = e.values.rgb * saturate(energy) * inten;
    float3 rgb = SpBlendScreen(e.color.rgb * bgAmt, saturate(web * e.color.a));
    return float4(rgb, e.color.a);
}
