// Neon Wireframe Relief: brightness-displaced glowing elevation scanlines.
// values : xyzw Color 1
// values2: xyzw Color 2
// values3: x Line Count   y Height (%)   z Thickness (%)   w Glow (%)
// values4: x Background (%)   y Mix (%)
// sparky:frame

float4 Effect(EffectInput e)
{
    float lines  = max(floor(e.values3.x + 0.5), 4.0);
    float height = (e.values3.y / 100.0) * 1.4;
    float thick  = saturate(e.values3.z / 100.0) * 0.35 + 0.04;
    float glow   = e.values3.w / 100.0;
    float bgAmt  = saturate(e.values4.x / 100.0);
    float mixAmt = saturate(e.values4.y / 100.0);

    float row = e.uv.y * lines;
    float baseRow = floor(row);
    float lineEnergy = 0.0;

    [unroll] for (int k = 0; k <= 2; k++)
    {
        float rIdx = baseRow + (float)k;
        float sampleY = saturate((rIdx + 0.5) / lines);
        float luma = SpLuma(Fetch(float2(e.uv.x, sampleY)).rgb);
        float targetRow = rIdx - luma * height;
        float dist = abs(row - targetRow);
        float core = 1.0 - smoothstep(0.0, thick, dist);
        float halo = exp(-dist * 3.5) * 0.45 * glow;
        lineEnergy = max(lineEnergy, core + halo);
    }

    float3 lineCol = lerp(e.values.rgb, e.values2.rgb, e.uv.y);
    float3 outRgb  = e.color.rgb * bgAmt + lineCol * lineEnergy * (0.75 + 0.55 * glow);
    return float4(lerp(e.color.rgb, saturate(outRgb), mixAmt), e.color.a);
}
