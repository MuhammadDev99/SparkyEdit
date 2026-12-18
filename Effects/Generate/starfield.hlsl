// Starfield: 6-layer 3D parallax flying stars with radial warp streaks.
// sparky:frame
//
// values  : rgba Color
// values2 : x Speed (%)  y Density (%)  z Warp Streaks (%)  w Star Size (%)
// values3 : xy Centre (uv)  z Background (0=Add Over Clip, 1=Deep Space)

float4 Effect(EffectInput e)
{
    float spd     = e.values2.x / 100.0;
    float density = saturate(e.values2.y / 100.0);
    float warp    = saturate(e.values2.z / 100.0);
    float sz      = max(e.values2.w / 100.0, 0.1) * 0.035;
    float2 ctr    = e.values3.xy;
    int   bgMode  = (int)(e.values3.z + 0.5);

    float2 p = (e.uv - ctr) * float2(e.aspect, 1.0);
    float3 stars = float3(0.0, 0.0, 0.0);
    float  t     = e.time * spd * 0.45;
    float  gridScale = lerp(4.0, 12.0, density);

    [unroll] for (int layer = 0; layer < 6; layer++)
    {
        float fl = (float)layer / 6.0;
        float depth = frac(fl - t);
        float scale = lerp(18.0, 1.2, depth) * (gridScale * 0.15);
        float fade  = smoothstep(0.0, 0.2, depth) * smoothstep(1.0, 0.85, depth);

        float2 sp = p * scale;
        // Stretch radially for warp streaks
        float  r  = length(p);
        float2 rDir = r > 1e-4 ? p / r : float2(1.0, 0.0);
        float2 perp = float2(-rDir.y, rDir.x);

        float2 cell = floor(sp + float2((float)layer * 17.3, (float)layer * 31.7));
        float2 f    = frac(sp + float2((float)layer * 17.3, (float)layer * 31.7)) - 0.5;
        float2 rnd  = SpHash22(cell);

        if (rnd.x > 1.0 - density * 0.85)
        {
            float2 starPos = (rnd - 0.5) * 0.65;
            float2 d = f - starPos;
            float  along = dot(d, rDir);
            float  across = dot(d, perp);
            float  stretch = 1.0 + warp * (1.0 - depth) * 7.5 * saturate(r * 2.5);
            float  dist = length(float2(along / stretch, across));
            float  rad  = sz * lerp(0.5, 1.8, rnd.y) * (1.0 - depth * 0.5);
            float  glow = exp(-dist * dist / max(rad * rad, 1e-5)) * 0.9
                        + smoothstep(rad * 0.9, 0.0, dist);
            float  twinkle = 0.7 + 0.3 * sin(e.time * 6.0 + rnd.x * 40.0);
            float3 tint = lerp(e.values.rgb, float3(1.0, 0.88, 0.72), rnd.y * 0.35);
            stars += tint * glow * fade * twinkle;
        }
    }

    float3 base = (bgMode == 1) ? float3(0.01, 0.012, 0.025) : e.color.rgb;
    return float4(saturate(base + stars), e.color.a);
}
