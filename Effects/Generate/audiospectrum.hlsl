// Audio Spectrum: live bars, mirrored bars, circular ring, and glowing wave driven by timeline audio.
// sparky:pointwise
// sparky:frame
//
// values  : x Style (0..3)  y Sensitivity (%)  z Bar Count  w Glow (%)
// values2 : b0..b3 (filled by SceneBuilder)
// values3 : b4..b7 (filled by SceneBuilder)
// values4 : x Hue (deg)  y Hue Spread (deg)  z Mix (%)

float SpectrumSample(EffectInput e, float x)
{
    float p = saturate(x) * 7.0;
    int   i = (int)floor(p);
    float f = frac(p);
    float b[8] = { e.values2.x, e.values2.y, e.values2.z, e.values2.w, e.values3.x, e.values3.y, e.values3.z, e.values3.w };
    float v0 = b[clamp(i, 0, 7)];
    float v1 = b[clamp(i + 1, 0, 7)];
    float smooth = lerp(v0, v1, f * f * (3.0 - 2.0 * f));
    float detail = 0.85 + 0.15 * sin(x * 37.0 + e.time * 9.0);
    return saturate(smooth * detail * max(e.values.y / 100.0, 0.1));
}

float4 Effect(EffectInput e)
{
    int   style  = (int)(e.values.x + 0.5);
    float bars   = clamp(round(e.values.z), 8.0, 64.0);
    float glow   = max(e.values.w / 100.0, 0.0);
    float hue0   = e.values4.x / 360.0;
    float spread = e.values4.y / 360.0;
    float mixA   = saturate(e.values4.z / 100.0);

    float core = 0.0;
    float halo = 0.0;
    float tCol = 0.5;

    if (style == 2) // Circular Ring
    {
        float2 p   = SpCentered(e.uv, e.aspect);
        float  r   = length(p);
        float  ang = atan2(p.y, p.x) / 6.2831853 + 0.5;
        float  cell = floor(ang * bars) / bars;
        float  inBar = smoothstep(0.38, 0.28, abs(frac(ang * bars) - 0.5));
        float  amp = SpectrumSample(e, abs(cell * 2.0 - 1.0)) * 0.24;
        float  baseR = 0.20;
        float  d = max(baseR - r, r - (baseR + amp));
        core = smoothstep(0.008, 0.0, d) * inBar;
        halo = exp(-max(d, 0.0) * 32.0) * inBar * 0.7;
        tCol = cell;
    }
    else if (style == 3) // Glow Wave
    {
        float amp = (SpectrumSample(e, e.uv.x) - 0.35) * 0.45 * sin(e.uv.x * 28.0 + e.time * 12.0);
        float d = abs((1.0 - e.uv.y) - (0.5 + amp));
        core = smoothstep(0.012, 0.002, d);
        halo = exp(-d * 35.0) * 0.85;
        tCol = e.uv.x;
    }
    else // Bars (0) or Mirror Bars (1)
    {
        float cell = floor(e.uv.x * bars) / bars;
        float inBar = smoothstep(0.38, 0.26, abs(frac(e.uv.x * bars) - 0.5));
        float amp = SpectrumSample(e, cell) * (style == 1 ? 0.40 : 0.72);
        float y = 1.0 - e.uv.y;
        float d = style == 1 ? (abs(y - 0.5) - amp) : (y - 0.08 - amp);
        float baseCut = style == 1 ? 1.0 : smoothstep(0.075, 0.085, y);
        core = smoothstep(0.008, 0.0, d) * inBar * baseCut;
        halo = exp(-max(d, 0.0) * 28.0) * inBar * baseCut * 0.65;
        tCol = cell;
    }

    float3 colLin = SpSrgbToLinear(SpHsvToRgb(float3(frac(hue0 + tCol * spread), 0.88, 1.0)));
    float3 specLin = colLin * (core * 1.15 + halo * glow * 0.85);

    float3 srcLin = SpSrgbToLinear(max(e.color.rgb, 0.0)) * mixA;
    float3 litLin = srcLin + specLin;
    const float kneeTop = 0.82;
    float3 over = max(litLin - kneeTop, 0.0);
    litLin = min(litLin, kneeTop) + (1.0 - kneeTop) * (1.0 - exp(-over / (1.0 - kneeTop)));

    float3 rgb = SpDither8(SpLinearToSrgb(max(litLin, 0.0)), SpUvToPixel(e.uv, e.aspect, 1080.0));
    return float4(rgb, mixA > 0.001 ? e.color.a : saturate(core + halo * glow));
}
