// Tesla Electro-Arcs: crackling high-voltage electric bolts & aura.
// values : xyzw Arc Color
// values2: x Bolts (1..8)   y Intensity (%)   z Jaggedness (%)   w Speed (%)
// values3: x Thickness (%)  y Aura (%)
// sparky:frame
// sparky:pointwise

float4 Effect(EffectInput e)
{
    int   bolts = clamp((int)(e.values2.x + 0.5), 1, 8);
    float inten = e.values2.y / 100.0;
    float jag   = e.values2.z / 100.0;
    float spd   = e.values2.w / 100.0;
    float thick = lerp(0.004, 0.025, saturate(e.values3.x / 100.0));
    float aura  = e.values3.y / 100.0;

    float t = floor(e.time * 18.0 * spd) * 0.37;
    float2 p = SpCentered(e.uv, e.aspect);

    float coreSum = 0.0;
    float auraSum = 0.0;

    [unroll] for (int i = 0; i < 8; i++)
    {
        if (i < bolts)
        {
            float fi = (float)i;
            float ang = fi * 0.78 + SpHash11(fi + t) * 0.4;
            float2 rp = SpRotate(p, ang);
            float n = (SpFbm(float2(rp.x * 5.0 * jag + fi * 11.0, t * 2.1 + fi), 3) - 0.5) * 0.32 * jag;
            float offset = (SpHash11(fi * 3.1 + t * 0.5) - 0.5) * 0.45;
            float d = abs(rp.y - offset - n);
            coreSum = max(coreSum, exp(-(d * d) / (thick * thick * 0.25)));
            auraSum += exp(-d / (thick * 3.2)) * 0.45;
        }
    }

    float3 arc = e.values.rgb * auraSum * aura * inten + lerp(e.values.rgb, float3(1.0, 1.0, 1.0), 0.85) * coreSum * inten * 1.4;
    float3 rgb = SpBlendScreen(e.color.rgb, saturate(arc * e.color.a));
    rgb = SpDither8(rgb, SpUvToPixel(e.uv, e.aspect, 1080.0));
    return float4(rgb, e.color.a);
}
