// 3D Horizon Grid: synthwave perspective floor, 2D HUD grid, and crosshair reticle.
// sparky:frame
//
// values  : rgba Color
// values2 : x Mode (0=3D Horizon, 1=2D HUD, 2=Reticle)  y Scale  z Line Width (%)  w Speed (%)
// values3 : x Horizon (%)  y Glow (%)  z Opacity (%)

float GridMask(float2 coord, float lw)
{
    float2 g = abs(frac(coord - 0.5) - 0.5) / max(fwidth(coord), 1e-4);
    float  d = min(g.x, g.y);
    return 1.0 - smoothstep(0.0, max(lw * 2.2, 0.5), d);
}

float4 Effect(EffectInput e)
{
    float op = saturate(e.values3.z / 100.0);
    if (op < 0.002)
        return e.color;

    int   mode    = (int)(e.values2.x + 0.5);
    float scale   = max(e.values2.y, 1.0);
    float lw      = saturate(e.values2.z / 100.0);
    float spd     = e.values2.w / 100.0;
    float horizon = saturate(e.values3.x / 100.0);
    float glowAmt = max(e.values3.y / 100.0, 0.0);

    float lineVal = 0.0;
    float glowVal = 0.0;

    if (mode == 0) // 3D Synthwave Horizon
    {
        float y = e.uv.y - horizon;
        if (y > 0.002)
        {
            float z = 0.35 / y;
            float x = (e.uv.x - 0.5) * e.aspect * z;
            float2 gp = float2(x, z - e.time * spd * 1.5) * (scale * 0.25);
            float  fade = smoothstep(0.002, 0.08, y);
            lineVal = GridMask(gp, lw) * fade;
            glowVal = exp(-abs(y) * 22.0) * 0.65 + lineVal * 0.6;
        }
        else
        {
            glowVal = exp(-abs(y) * 22.0) * 0.65;
        }
    }
    else if (mode == 1) // 2D HUD Grid
    {
        float2 gp = (e.uv - 0.5) * float2(e.aspect, 1.0) * scale + float2(e.time * spd * 0.35, 0.0);
        lineVal = GridMask(gp, lw);
        glowVal = lineVal * 0.5;
    }
    else // Crosshair Reticle
    {
        float2 p = (e.uv - 0.5) * float2(e.aspect, 1.0);
        float  r = length(p);
        float  thick = 0.002 + lw * 0.006;
        float  axisX = smoothstep(thick, 0.0, abs(p.y)) * smoothstep(0.45, 0.04, r);
        float  axisY = smoothstep(thick, 0.0, abs(p.x)) * smoothstep(0.45, 0.04, r);
        float  ring1 = smoothstep(thick, 0.0, abs(r - 0.16));
        float  ring2 = smoothstep(thick, 0.0, abs(r - 0.32));
        float  ticks = smoothstep(thick * 1.4, 0.0, abs(frac(r * scale * 0.6 - e.time * spd * 0.2) - 0.5) * 0.12)
                     * smoothstep(0.46, 0.42, r) * smoothstep(0.08, 0.1, r);
        lineVal = saturate(max(max(axisX, axisY), max(ring1, ring2)) + ticks * 0.5);
        glowVal = lineVal * 0.6;
    }

    float3 addCol = e.values.rgb * (lineVal + glowVal * glowAmt * 0.65) * op;
    return float4(saturate(e.color.rgb + addCol), e.color.a);
}
