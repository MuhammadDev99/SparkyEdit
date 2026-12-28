// Neon Cyberpunk CC: cyan/indigo shadows + hot magenta highlights + dual-scale Karis neon bloom + glossy contrast.
// sparky:multipass
//
// values  : x Neon Glow (%)  y Glow Radius (%)  z Cyan Shadows (%)  w Pink Highlights (%)
// values2 : x Contrast (%)   y Saturation (%)

float3 CpLinearTap(float2 uv)
{
    float4 s = Fetch(saturate(uv));
    return SpSrgbToLinear(max(s.rgb, 0.0)) * s.a;
}

float4 Bright(EffectInput e)
{
    float2 h = 0.5 * PassTexel();
    float3 a = CpLinearTap(e.uv + float2(-h.x, -h.y));
    float3 b = CpLinearTap(e.uv + float2( h.x, -h.y));
    float3 c = CpLinearTap(e.uv + float2(-h.x,  h.y));
    float3 d = CpLinearTap(e.uv + float2( h.x,  h.y));
    float wa = SpKarisWeight(a);
    float wb = SpKarisWeight(b);
    float wc = SpKarisWeight(c);
    float wd = SpKarisWeight(d);
    float3 m = (a * wa + b * wb + c * wc + d * wd) / max(wa + wb + wc + wd, 0.0001);

    float br = max(m.r, max(m.g, m.b));
    float k  = saturate((br - 0.18) / 0.82);
    return float4(m * k, 1.0);
}

float4 Down(EffectInput e)
{
    float  spread = clamp(e.values.y / 50.0, 0.3, 3.0);
    float2 o = 0.75 * PassTexel() * spread;
    float3 s = Fetch(e.uv).rgb * 4.0;
    s += Fetch(saturate(e.uv + float2(-o.x, -o.y))).rgb;
    s += Fetch(saturate(e.uv + float2( o.x, -o.y))).rgb;
    s += Fetch(saturate(e.uv + float2(-o.x,  o.y))).rgb;
    s += Fetch(saturate(e.uv + float2( o.x,  o.y))).rgb;
    return float4(s / 8.0, 1.0);
}

float4 Up(EffectInput e)
{
    float  spread = clamp(e.values.y / 50.0, 0.3, 3.0);
    float2 o = PassTexel() * spread;
    float3 s = 0.0;
    s += Fetch(saturate(e.uv + float2(-2.0 * o.x,  0.0))).rgb;
    s += Fetch(saturate(e.uv + float2( 2.0 * o.x,  0.0))).rgb;
    s += Fetch(saturate(e.uv + float2( 0.0, -2.0 * o.y))).rgb;
    s += Fetch(saturate(e.uv + float2( 0.0,  2.0 * o.y))).rgb;
    s += Fetch(saturate(e.uv + float2(-o.x, -o.y))).rgb * 2.0;
    s += Fetch(saturate(e.uv + float2( o.x, -o.y))).rgb * 2.0;
    s += Fetch(saturate(e.uv + float2(-o.x,  o.y))).rgb * 2.0;
    s += Fetch(saturate(e.uv + float2( o.x,  o.y))).rgb * 2.0;
    return float4(s / 12.0 + FetchPass(SPARKY_PASS_DOWN1, e.uv).rgb * 0.7, 1.0);
}

float4 Final(EffectInput e)
{
    float glowAmt  = max(e.values.x / 100.0, 0.0);
    float cyanAmt  = saturate(e.values.z / 100.0);
    float pinkAmt  = saturate(e.values.w / 100.0);
    float contrast = saturate(e.values2.x / 100.0);
    float sat      = max(e.values2.y / 100.0, 0.0);

    float3 baseLin = SpSrgbToLinear(max(Fetch(e.uv).rgb, 0.0));
    float  lum     = SpLuma(baseLin);

    // Split tone: electric cyan/indigo shadows + hot magenta/neon highlights
    float shMask = saturate(1.0 - lum * 2.2);
    float hiMask = saturate((lum - 0.25) / 0.75);
    float3 cyanWash = float3(0.06, 0.85, 1.25);
    float3 pinkWash = float3(1.30, 0.28, 0.95);
    baseLin = lerp(baseLin, baseLin * cyanWash + float3(0.0, 0.02, 0.04), shMask * cyanAmt * 0.55);
    baseLin = lerp(baseLin, baseLin * pinkWash, hiMask * pinkAmt * 0.45);

    // Dual-scale neon bloom tinted magenta/cyan
    float3 gCore = FetchPass(SPARKY_PASS_BRIGHT, e.uv).rgb;
    float3 gWide = FetchPass(SPARKY_PASS_UP1, e.uv).rgb;
    float3 neonTint = lerp(float3(1.0, 1.0, 1.0), lerp(cyanWash, pinkWash, saturate(lum * 1.4)), 0.55);
    baseLin += (gCore * 0.45 + gWide * 0.90) * neonTint * (glowAmt * 0.85);

    // Glossy contrast + highlight rolloff
    if (contrast > 0.001)
        baseLin = max(SpContrast(baseLin, 1.0 + contrast * 0.65, 0.18), 0.0);

    float maxC = max(baseLin.r, max(baseLin.g, baseLin.b));
    if (maxC > 0.80)
    {
        float3 over = max(baseLin - 0.80, 0.0);
        baseLin = min(baseLin, 0.80) + 0.20 * (1.0 - exp(-over / 0.20));
    }

    float3 rgb = SpLinearToSrgb(max(baseLin, 0.0));
    rgb = saturate(SpSaturation(rgb, sat));

    rgb = SpDither8(saturate(rgb), SpUvToPixel(e.uv, e.aspect, 1080.0));
    return float4(rgb, e.color.a);
}
