// Silk Glow CC: After Effects Quality CC look for Shorts & music edits.
// Edge-preserving bilateral skin/surface smoothing -> denoised edge crispness -> dreamy Pro-Mist/Orton highlight bloom -> glossy S-curve contrast -> skin-safe vibrance.
// sparky:multipass
//
// values  : x Smooth (%)  y Crispness (%)  z Glow (%)  w Glow Radius (%)
// values2 : x Contrast (%)  y Vibrance (%)

float4 Bilateral1D(float2 uv, float2 stepVec, float smoothAmt)
{
    float4 center = Fetch(uv);
    if (smoothAmt < 0.001)
        return center;

    float sigmaR = lerp(0.03, 0.14, smoothAmt);
    float inv2SigmaR2 = 1.0 / (2.0 * sigmaR * sigmaR);
    float inv2SigmaS2 = 1.0 / (2.0 * 2.2 * 2.2);

    float3 acc  = center.rgb;
    float  wsum = 1.0;

    [unroll]
    for (int i = -4; i <= 4; i++)
    {
        if (i == 0)
            continue;
        float  fi = (float)i;
        float4 s  = Fetch(uv + stepVec * fi);
        float3 d  = s.rgb - center.rgb;
        float  w  = exp(-(fi * fi) * inv2SigmaS2 - dot(d, d) * inv2SigmaR2) * s.a;
        acc  += s.rgb * w;
        wsum += w;
    }

    float3 smoothed = acc / max(wsum, 0.0001);
    return float4(lerp(center.rgb, smoothed, smoothAmt), center.a);
}

// Pass 1: Horizontal edge-preserving bilateral smooth
float4 SmoothH(EffectInput e)
{
    float amt = saturate(e.values.x / 100.0);
    return Bilateral1D(e.uv, float2(PassTexel().x, 0.0) * (0.7 + 1.6 * amt), amt);
}

// Pass 2: Vertical edge-preserving bilateral smooth
float4 SmoothV(EffectInput e)
{
    float amt = saturate(e.values.x / 100.0);
    return Bilateral1D(e.uv, float2(0.0, PassTexel().y) * (0.7 + 1.6 * amt), amt);
}

float3 SilkTapLinear(float2 uv)
{
    float4 s = Fetch(uv);
    return SpSrgbToLinear(max(s.rgb, 0.0)) * s.a;
}

float3 SilkKnee(float3 c)
{
    const float thLin = 0.15; // perceptual ~0.42 sRGB: blooms highlights & bright skin sheen
    float br   = max(c.r, max(c.g, c.b));
    float knee = 0.18;
    float soft = clamp(br - thLin + knee, 0.0, 2.0 * knee);
    soft       = soft * soft / (4.0 * knee);
    float k    = max(soft, br - thLin) / max(br, 0.0001);
    return c * k + c * 0.18; // subtle 18% full-range mid-highlight Pro-Mist diffusion
}

// Pass 3: 2x2 Karis-averaged linear highlight extraction
float4 Bright(EffectInput e)
{
    float2 h  = 0.5 * PassTexel();
    float3 a  = SilkTapLinear(e.uv + float2(-h.x, -h.y));
    float3 b  = SilkTapLinear(e.uv + float2( h.x, -h.y));
    float3 c  = SilkTapLinear(e.uv + float2(-h.x,  h.y));
    float3 d  = SilkTapLinear(e.uv + float2( h.x,  h.y));
    float wa  = SpKarisWeight(a);
    float wb  = SpKarisWeight(b);
    float wc  = SpKarisWeight(c);
    float wd  = SpKarisWeight(d);
    float3 m  = (a * wa + b * wb + c * wc + d * wd) / max(wa + wb + wc + wd, 0.0001);
    return float4(SilkKnee(m), 1.0);
}

// Passes 4-5: Dual Kawase 5-tap downsample
float4 Down(EffectInput e)
{
    float spread = clamp(e.values.w / 40.0, 0.25, 4.0);
    float2 o = 0.5 * PassTexel() * spread;
    float3 s = Fetch(e.uv).rgb * 4.0;
    s += Fetch(e.uv + float2(-o.x, -o.y)).rgb;
    s += Fetch(e.uv + float2( o.x, -o.y)).rgb;
    s += Fetch(e.uv + float2(-o.x,  o.y)).rgb;
    s += Fetch(e.uv + float2( o.x,  o.y)).rgb;
    return float4(s / 8.0, 1.0);
}

// Pass 6: Dual Kawase 8-tap upsample + down1
float4 Up(EffectInput e)
{
    float spread = clamp(e.values.w / 40.0, 0.25, 4.0);
    float2 o = PassTexel() * spread;
    float3 s = 0.0;
    s += Fetch(e.uv + float2(-2.0 * o.x, 0.0)).rgb;
    s += Fetch(e.uv + float2( 2.0 * o.x, 0.0)).rgb;
    s += Fetch(e.uv + float2(0.0, -2.0 * o.y)).rgb;
    s += Fetch(e.uv + float2(0.0,  2.0 * o.y)).rgb;
    s += Fetch(e.uv + float2(-o.x, -o.y)).rgb * 2.0;
    s += Fetch(e.uv + float2( o.x, -o.y)).rgb * 2.0;
    s += Fetch(e.uv + float2(-o.x,  o.y)).rgb * 2.0;
    s += Fetch(e.uv + float2( o.x,  o.y)).rgb * 2.0;
    return float4(s / 12.0 + FetchPass(SPARKY_PASS_DOWN1, e.uv).rgb, 1.0);
}

float3 FilmicRolloff(float3 c)
{
    const float kneeTop = 0.78;
    float maxC = max(c.r, max(c.g, c.b));
    if (maxC <= kneeTop)
        return c;
    float3 over   = max(c - kneeTop, 0.0);
    float3 rolled = min(c, kneeTop) + (1.0 - kneeTop) * (1.0 - exp(-over / (1.0 - kneeTop)));
    float  lum    = dot(rolled, float3(0.2126, 0.7152, 0.0722));
    float  desat  = saturate((maxC - kneeTop) * 0.22);
    return lerp(rolled, float3(1.0, 0.98, 0.95) * lum, desat * 0.35);
}

// Pass 7: Crispness on smoothed base + dreamy Orton/Pro-Mist glow + glossy S-curve + skin-safe vibrance
float4 Final(EffectInput e)
{
    float3 sm = FetchPass(SPARKY_PASS_SMOOTH_V, e.uv).rgb;

    // 1. Crispness: unsharp mask on the already-denoised image (pops eyes, hair, outlines without grain)
    float crisp = saturate(e.values.y / 100.0);
    if (crisp > 0.001)
    {
        float2 d = PassTexel() * 1.25;
        float3 blur4 = (FetchPass(SPARKY_PASS_SMOOTH_V, e.uv + float2(-d.x, -d.y)).rgb
                      + FetchPass(SPARKY_PASS_SMOOTH_V, e.uv + float2( d.x, -d.y)).rgb
                      + FetchPass(SPARKY_PASS_SMOOTH_V, e.uv + float2(-d.x,  d.y)).rgb
                      + FetchPass(SPARKY_PASS_SMOOTH_V, e.uv + float2( d.x,  d.y)).rgb) * 0.25;
        float3 detail = clamp(sm - blur4, -0.3, 0.3);
        sm = saturate(sm + detail * (crisp * 1.35));
    }

    float3 baseLin = SpSrgbToLinear(max(sm, 0.0));

    // 2. Dreamy Orton / Pro-Mist glow
    float glowAmt = max(e.values.z / 100.0, 0.0);
    if (glowAmt > 0.001)
    {
        float3 gCore = FetchPass(SPARKY_PASS_BRIGHT, e.uv).rgb;
        float3 gWide = FetchPass(SPARKY_PASS_UP1, e.uv).rgb;
        float3 glowLin = (gCore * 0.45 + gWide * 0.85) * glowAmt;

        // Subtle Orton soft-light contrast lift + linear optical bloom
        float3 orton = SpBlendSoftLight(saturate(SpLinearToSrgb(baseLin)), saturate(SpLinearToSrgb(glowLin)));
        baseLin = lerp(baseLin, SpSrgbToLinear(orton), saturate(glowAmt * 0.25)) + glowLin * 0.75;
    }

    // 3. Glossy S-curve contrast + deep shadow toe + creamy highlight rolloff
    float contrast = saturate(e.values2.x / 100.0);
    if (contrast > 0.001)
    {
        float  toe = contrast * 0.015;
        baseLin = max(baseLin - toe * (1.0 - saturate(baseLin * 4.0)), 0.0);
        baseLin = max(SpContrast(baseLin, 1.0 + contrast * 0.65, 0.18), 0.0);
    }
    baseLin = FilmicRolloff(baseLin);

    float3 rgb = SpLinearToSrgb(max(baseLin, 0.0));

    // 4. Skin-safe vibrance
    float vib = e.values2.y / 100.0;
    if (abs(vib) > 0.001)
    {
        float mx  = max(rgb.r, max(rgb.g, rgb.b));
        float mn  = min(rgb.r, min(rgb.g, rgb.b));
        float sat = mx - mn;
        float skinGuard = saturate((rgb.r - rgb.g) * 3.0) * saturate((rgb.g - rgb.b) * 3.0);
        float amt = vib * (1.0 - sat) * (1.0 - 0.45 * skinGuard);
        rgb = saturate(SpSaturation(rgb, 1.0 + amt));
    }

    rgb = SpDither8(rgb, SpUvToPixel(e.uv, e.aspect, 1080.0));
    return float4(rgb, e.color.a);
}
