// Neon Laser Scan: sweeping cyber laser beams with hot core & halo.
// values : xyzw Laser Color
// values2: x Beams (1..10)   y Speed (%)   z Thickness (%)   w Intensity (%)
// values3: x Angle (deg)    y Cross Grid (0/1)
// sparky:frame
// sparky:pointwise

float4 Effect(EffectInput e)
{
    float beams = max(floor(e.values2.x + 0.5), 1.0);
    float spd   = e.values2.y / 100.0;
    float thick = lerp(0.002, 0.025, saturate(e.values2.z / 100.0));
    float inten = e.values2.w / 100.0;
    float ang   = radians(e.values3.x);
    float cross = e.values3.y;

    float2 p = SpRotate(SpCentered(e.uv, e.aspect), ang);
    float  t = e.time * spd * 0.55;

    float py = frac(p.y * beams + t);
    float d1 = min(py, 1.0 - py) / beams;
    float beam1 = exp(-d1 / thick) * 0.75 + exp(-(d1 * d1) / (thick * thick * 0.12));

    float beam2 = 0.0;
    if (cross > 0.5)
    {
        float px = frac(p.x * beams * 0.75 - t * 0.8);
        float d2 = min(px, 1.0 - px) / (beams * 0.75);
        beam2 = exp(-d2 / thick) * 0.55 + exp(-(d2 * d2) / (thick * thick * 0.12)) * 0.7;
    }

    float energy = saturate((beam1 + beam2) * inten);
    float3 laser = lerp(e.values.rgb, float3(1.0, 1.0, 1.0), saturate(energy * 0.5)) * energy;
    float3 rgb = SpBlendScreen(e.color.rgb, saturate(laser * e.color.a));
    rgb = SpDither8(rgb, SpUvToPixel(e.uv, e.aspect, 1080.0));
    return float4(rgb, e.color.a);
}
