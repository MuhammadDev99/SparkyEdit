// Velocity Glow Flash: blown-out white-core highlight bloom + exposure boost + horizontal RGB kick + creamy rolloff.
// sparky:multipass
//
// values  : x Flash Exposure (%)  y Glow Intensity (%)  z Glow Radius (%)  w RGB Kick (%)
// values2 : x Threshold (%)       y Contrast (%)

float3 VfLinearTap(float2 uv)
{
    float4 s = Fetch(saturate(uv));
    return SpSrgbToLinear(max(s.rgb, 0.0)) * s.a;
}

float4 Bright(EffectInput e)
{
    float th = saturate(e.values2.x / 100.0);
    float2 h = 0.5 * PassTexel();
    float3 a = VfLinearTap(e.uv + float2(-h.x, -h.y));
    float3 b = VfLinearTap(e.uv + float2( h.x, -h.y));
    float3 c = VfLinearTap(e.uv + float2(-h.x,  h.y));
    float3 d = VfLinearTap(e.uv + float2( h.x,  h.y));
    float wa = SpKarisWeight(a);
    float wb = SpKarisWeight(b);
    float wc = SpKarisWeight(c);
    float wd = SpKarisWeight(d);
    float3 m = (a * wa + b * wb + c * wc + d * wd) / max(wa + wb + wc + wd, 0.0001);

    float thLin = th * th;
    float br = max(m.r, max(m.g, m.b));
    float k  = saturate((br - thLin) / max(1.0 - thLin, 0.05));
    return float4(m * k + m * 0.12, 1.0);
}

float4 Down(EffectInput e)
{
    float  spread = clamp(e.values.z / 50.0, 0.3, 3.0);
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
    float  spread = clamp(e.values.z / 50.0, 0.3, 3.0);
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
    return float4(s / 12.0 + FetchPass(SPARKY_PASS_DOWN1, e.uv).rgb * 0.75, 1.0);
}

float4 Final(EffectInput e)
{
    float flashExp = max(e.values.x / 100.0, 0.0);
    float glowAmt  = max(e.values.y / 100.0, 0.0);
    float rgbKick  = saturate(e.values.w / 100.0);
    float contrast = saturate(e.values2.y / 100.0);

    float3 base = Fetch(e.uv).rgb;
    if (rgbKick > 0.001)
    {
        float off = rgbKick * 0.012;
        base.r = Fetch(saturate(e.uv + float2( off, 0.0))).r;
        base.b = Fetch(saturate(e.uv + float2(-off, 0.0))).b;
    }

    float3 baseLin = SpSrgbToLinear(max(base, 0.0)) * (1.0 + flashExp * 1.45);
    float3 gCore = FetchPass(SPARKY_PASS_BRIGHT, e.uv).rgb;
    float3 gWide = FetchPass(SPARKY_PASS_UP1, e.uv).rgb;
    float3 glowLin = (gCore * 0.45 + gWide * 0.95) * glowAmt;

    // White-core bloom addition + contrast
    float3 colLin = baseLin + glowLin + SpLuma(glowLin) * 0.25;
    if (contrast > 0.001)
        colLin = max(SpContrast(colLin, 1.0 + contrast * 0.55, 0.18), 0.0);

    // Creamy filmic highlight rolloff
    float maxC = max(colLin.r, max(colLin.g, colLin.b));
    if (maxC > 0.75)
    {
        float3 over = max(colLin - 0.75, 0.0);
        colLin = min(colLin, 0.75) + 0.25 * (1.0 - exp(-over / 0.25));
    }

    float3 rgb = SpLinearToSrgb(max(colLin, 0.0));
    rgb = SpDither8(saturate(rgb), SpUvToPixel(e.uv, e.aspect, 1080.0));
    return float4(rgb, e.color.a);
}
