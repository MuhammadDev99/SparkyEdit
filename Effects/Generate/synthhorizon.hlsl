// Synthwave Horizon: 80s Outrun striped sunset orb + 3D perspective neon floor grid.
// values : xyzw Sun Color
// values2: xyzw Grid Color
// values3: x Horizon (%)   y Speed (%)   z Sun Size (%)   w Intensity (%)
// values4: x Background (%)
// sparky:frame
// sparky:pointwise

float4 Effect(EffectInput e)
{
    float horiz  = clamp(e.values3.x / 100.0, 0.2, 0.9);
    float spd    = e.values3.y / 100.0;
    float sunR   = max(e.values3.z / 100.0, 0.04);
    float inten  = e.values3.w / 100.0;
    float bgAmt  = saturate(e.values4.x / 100.0);

    float3 synth = float3(0.0, 0.0, 0.0);
    if (e.uv.y < horiz)
    {
        float2 sp = (e.uv - float2(0.5, horiz - sunR * 0.45)) * float2(e.aspect, 1.0);
        float  d  = length(sp);
        float  sun = 1.0 - smoothstep(sunR - 0.005, sunR + 0.005, d);
        float  cut = step(0.0, sin((e.uv.y - horiz) * 140.0) + (horiz - e.uv.y) * 3.5);
        float3 sunGrad = lerp(e.values.rgb, float3(1.0, 0.88, 0.25), saturate((horiz - e.uv.y) / (sunR * 1.5)));
        synth += sunGrad * sun * cut * 1.25;
        synth += e.values.rgb * exp(-d / (sunR * 0.85)) * 0.35;
    }
    else
    {
        float z = max(e.uv.y - horiz, 0.004);
        float2 gp = float2((e.uv.x - 0.5) * e.aspect / z, 0.35 / z + e.time * spd * 1.8);
        float2 gf = abs(frac(gp) - 0.5);
        float  gLine = 1.0 - smoothstep(0.02, 0.07, min(gf.x, gf.y));
        float  fade  = smoothstep(0.0, 0.06, z);
        synth += e.values2.rgb * gLine * fade * 1.2;
    }

    float hGlow = exp(-abs(e.uv.y - horiz) * 28.0) * 0.65;
    synth += lerp(e.values.rgb, e.values2.rgb, 0.5) * hGlow;

    float3 rgb = SpBlendScreen(e.color.rgb * bgAmt, saturate(synth * inten * e.color.a));
    rgb = SpDither8(rgb, SpUvToPixel(e.uv, e.aspect, 1080.0));
    return float4(rgb, e.color.a);
}
