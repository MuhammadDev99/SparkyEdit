// 4K Quality CC: Viral Topaz/CapCut/AE crisp glossy CC look.
// sparky:multipass
//
// values  : x Sharpen (%)  y Denoise (%)  z Contrast (%)  w Gloss Bloom (%)
// values2 : x Vibrance (%) y Shadow Depth (%)

float4 QccBilateral1D(float2 uv, float2 stepVec, float amt)
{
    float4 center = Fetch(uv);
    if (amt < 0.001)
        return center;

    float sigmaR = lerp(0.025, 0.11, amt);
    float inv2SigmaR2 = 1.0 / (2.0 * sigmaR * sigmaR);
    float inv2SigmaS2 = 1.0 / (2.0 * 2.0 * 2.0);

    float3 acc  = center.rgb * max(center.a, 0.0001);
    float  wsum = max(center.a, 0.0001);

    [unroll]
    for (int i = -4; i <= 4; i++)
    {
        if (i == 0)
            continue;
        float  fi = (float)i;
        float4 s  = Fetch(saturate(uv + stepVec * fi));
        float3 d  = s.rgb - center.rgb;
        float  w  = exp(-(fi * fi) * inv2SigmaS2 - dot(d, d) * inv2SigmaR2) * s.a;
        acc  += s.rgb * w;
        wsum += w;
    }
    return float4(lerp(center.rgb, acc / max(wsum, 0.0001), amt), center.a);
}

float4 SmoothH(EffectInput e)
{
    float amt = saturate(e.values.y / 100.0);
    return QccBilateral1D(e.uv, float2(PassTexel().x, 0.0) * (0.65 + 1.25 * amt), amt);
}

float4 SmoothV(EffectInput e)
{
    float amt = saturate(e.values.y / 100.0);
    return QccBilateral1D(e.uv, float2(0.0, PassTexel().y) * (0.65 + 1.25 * amt), amt);
}

float3 QccLinearTap(float2 uv)
{
    float4 s = Fetch(saturate(uv));
    return SpSrgbToLinear(max(s.rgb, 0.0)) * s.a;
}

float4 BloomD1(EffectInput e)
{
    float2 h = 0.5 * PassTexel();
    float3 a = QccLinearTap(e.uv + float2(-h.x, -h.y));
    float3 b = QccLinearTap(e.uv + float2( h.x, -h.y));
    float3 c = QccLinearTap(e.uv + float2(-h.x,  h.y));
    float3 d = QccLinearTap(e.uv + float2( h.x,  h.y));
    float wa = SpKarisWeight(a);
    float wb = SpKarisWeight(b);
    float wc = SpKarisWeight(c);
    float wd = SpKarisWeight(d);
    float3 m = (a * wa + b * wb + c * wc + d * wd) / max(wa + wb + wc + wd, 0.0001);

    float br = max(m.r, max(m.g, m.b));
    float k  = saturate((br - 0.30) / 0.70);
    return float4(m * k, 1.0);
}

float4 Down(EffectInput e)
{
    float2 o = 0.75 * PassTexel();
    float3 s = Fetch(e.uv).rgb * 4.0;
    s += Fetch(saturate(e.uv + float2(-o.x, -o.y))).rgb;
    s += Fetch(saturate(e.uv + float2( o.x, -o.y))).rgb;
    s += Fetch(saturate(e.uv + float2(-o.x,  o.y))).rgb;
    s += Fetch(saturate(e.uv + float2( o.x,  o.y))).rgb;
    return float4(s / 8.0, 1.0);
}

float4 Up(EffectInput e)
{
    float2 o = PassTexel();
    float3 s = 0.0;
    s += Fetch(saturate(e.uv + float2(-2.0 * o.x,  0.0))).rgb;
    s += Fetch(saturate(e.uv + float2( 2.0 * o.x,  0.0))).rgb;
    s += Fetch(saturate(e.uv + float2( 0.0, -2.0 * o.y))).rgb;
    s += Fetch(saturate(e.uv + float2( 0.0,  2.0 * o.y))).rgb;
    s += Fetch(saturate(e.uv + float2(-o.x, -o.y))).rgb * 2.0;
    s += Fetch(saturate(e.uv + float2( o.x, -o.y))).rgb * 2.0;
    s += Fetch(saturate(e.uv + float2(-o.x,  o.y))).rgb * 2.0;
    s += Fetch(saturate(e.uv + float2( o.x,  o.y))).rgb * 2.0;
    return float4(s / 12.0 + FetchPass(SPARKY_PASS_BLOOM_D1, e.uv).rgb * 0.65, 1.0);
}

float4 Final(EffectInput e)
{
    float sharpen  = saturate(e.values.x / 100.0);
    float contrast = saturate(e.values.z / 100.0);
    float bloomAmt = saturate(e.values.w / 100.0);
    float vib      = e.values2.x / 100.0;
    float shDepth  = saturate(e.values2.y / 100.0);

    float3 sm = FetchPass(SPARKY_PASS_SMOOTH_V, e.uv).rgb;

    // 2-scale denoised unsharp sharpening
    if (sharpen > 0.001)
    {
        float2 d1 = PassTexel() * 1.1;
        float2 d2 = PassTexel() * 2.6;
        float3 b1 = (FetchPass(SPARKY_PASS_SMOOTH_V, saturate(e.uv + float2(-d1.x, -d1.y))).rgb
                   + FetchPass(SPARKY_PASS_SMOOTH_V, saturate(e.uv + float2( d1.x, -d1.y))).rgb
                   + FetchPass(SPARKY_PASS_SMOOTH_V, saturate(e.uv + float2(-d1.x,  d1.y))).rgb
                   + FetchPass(SPARKY_PASS_SMOOTH_V, saturate(e.uv + float2( d1.x,  d1.y))).rgb) * 0.25;
        float3 b2 = (FetchPass(SPARKY_PASS_SMOOTH_V, saturate(e.uv + float2(-d2.x,  0.0))).rgb
                   + FetchPass(SPARKY_PASS_SMOOTH_V, saturate(e.uv + float2( d2.x,  0.0))).rgb
                   + FetchPass(SPARKY_PASS_SMOOTH_V, saturate(e.uv + float2( 0.0, -d2.y))).rgb
                   + FetchPass(SPARKY_PASS_SMOOTH_V, saturate(e.uv + float2( 0.0,  d2.y))).rgb) * 0.25;
        float3 detail1 = clamp(sm - b1, -0.3, 0.3);
        float3 detail2 = clamp(sm - b2, -0.25, 0.25);
        sm = saturate(sm + detail1 * (sharpen * 1.15) + detail2 * (sharpen * 0.45));
    }

    float3 baseLin = SpSrgbToLinear(max(sm, 0.0));

    // Soft linear highlight bloom
    if (bloomAmt > 0.001)
    {
        float3 glow = FetchPass(SPARKY_PASS_BLOOM_UP, e.uv).rgb * (bloomAmt * 0.65);
        baseLin += glow;
    }

    // Glossy S-curve contrast + deep shadow depth
    if (shDepth > 0.001)
    {
        float lum = SpLuma(baseLin);
        baseLin = max(baseLin - (shDepth * 0.045) * (1.0 - saturate(lum * 3.5)), 0.0);
    }
    if (contrast > 0.001)
    {
        baseLin = max(SpContrast(baseLin, 1.0 + contrast * 0.70, 0.18), 0.0);
    }

    // Creamy highlight rolloff
    float maxC = max(baseLin.r, max(baseLin.g, baseLin.b));
    if (maxC > 0.80)
    {
        float3 over = max(baseLin - 0.80, 0.0);
        baseLin = min(baseLin, 0.80) + 0.20 * (1.0 - exp(-over / 0.20));
    }

    float3 rgb = SpLinearToSrgb(max(baseLin, 0.0));

    // Skin-safe vibrance
    if (abs(vib) > 0.001)
    {
        float mx = max(rgb.r, max(rgb.g, rgb.b));
        float mn = min(rgb.r, min(rgb.g, rgb.b));
        float sat = mx - mn;
        float skinGuard = saturate((rgb.r - rgb.g) * 3.0) * saturate((rgb.g - rgb.b) * 3.0);
        rgb = saturate(SpSaturation(rgb, 1.0 + vib * (1.0 - sat) * (1.0 - 0.45 * skinGuard)));
    }

    rgb = SpDither8(saturate(rgb), SpUvToPixel(e.uv, e.aspect, 1080.0));
    return float4(rgb, e.color.a);
}
