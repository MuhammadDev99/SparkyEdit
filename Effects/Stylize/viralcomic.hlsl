// Viral Comic HDR: airbrushed painterly smoothing + 2-level local HDR clarity sculpting + glossy S-curve + crisp dark comic ink contours.
// sparky:multipass
//
// values  : x Smoothness (%)  y Ink Outline (%)  z Outline Width (px)  w Outline Detail (%)
// values2 : x HDR Clarity (%) y Contrast (%)     z Saturation (%)

float4 VcBilateral1D(float2 uv, float2 stepVec, float smoothAmt, float sigmaR)
{
    float4 center = Fetch(uv);
    if (smoothAmt < 0.001)
        return center;

    float inv2SigmaR2 = 1.0 / (2.0 * sigmaR * sigmaR);
    float inv2SigmaS2 = 1.0 / (2.0 * 2.3 * 2.3);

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

    float3 smoothed = acc / max(wsum, 0.0001);
    return float4(lerp(center.rgb, smoothed, smoothAmt), center.a);
}

// Pass 1: First horizontal edge-preserving bilateral smooth
float4 SmoothH(EffectInput e)
{
    float amt    = saturate(e.values.x / 100.0);
    float sigmaR = lerp(0.035, 0.13, amt);
    return VcBilateral1D(e.uv, float2(PassTexel().x, 0.0) * (0.6 + 1.1 * amt), amt, sigmaR);
}

// Pass 2: First vertical edge-preserving bilateral smooth
float4 SmoothV(EffectInput e)
{
    float amt    = saturate(e.values.x / 100.0);
    float sigmaR = lerp(0.035, 0.13, amt);
    return VcBilateral1D(e.uv, float2(0.0, PassTexel().y) * (0.6 + 1.1 * amt), amt, sigmaR);
}

// Pass 3: Second wider horizontal bilateral smooth for airbrushed comic surfaces
float4 Smooth2H(EffectInput e)
{
    float amt    = saturate(e.values.x / 100.0);
    float sigmaR = lerp(0.04, 0.16, amt);
    return VcBilateral1D(e.uv, float2(PassTexel().x, 0.0) * (1.0 + 1.8 * amt), amt, sigmaR);
}

// Pass 4: Second wider vertical bilateral smooth for airbrushed comic surfaces
float4 Smooth2V(EffectInput e)
{
    float amt    = saturate(e.values.x / 100.0);
    float sigmaR = lerp(0.04, 0.16, amt);
    return VcBilateral1D(e.uv, float2(0.0, PassTexel().y) * (1.0 + 1.8 * amt), amt, sigmaR);
}

// Passes 5-6: 9-tap dual-ring wide blur used for the 2-level HDR clarity pyramid (0.5x & 0.25x)
float4 BlurWide(EffectInput e)
{
    float2 o1 = PassTexel() * 1.5;
    float2 o2 = PassTexel() * 3.0;

    float3 sum = Fetch(e.uv).rgb * 2.0;
    sum += Fetch(saturate(e.uv + float2( o1.x,  0.0))).rgb;
    sum += Fetch(saturate(e.uv + float2(-o1.x,  0.0))).rgb;
    sum += Fetch(saturate(e.uv + float2( 0.0,  o1.y))).rgb;
    sum += Fetch(saturate(e.uv + float2( 0.0, -o1.y))).rgb;
    sum += Fetch(saturate(e.uv + float2( o2.x,  o2.y))).rgb;
    sum += Fetch(saturate(e.uv + float2(-o2.x,  o2.y))).rgb;
    sum += Fetch(saturate(e.uv + float2( o2.x, -o2.y))).rgb;
    sum += Fetch(saturate(e.uv + float2(-o2.x, -o2.y))).rgb;
    return float4(sum / 10.0, 1.0);
}

float3 VcOverlay(float3 b, float3 s)
{
    return lerp(2.0 * b * s, 1.0 - 2.0 * (1.0 - b) * (1.0 - s), step(0.5, b));
}

float3 VcHighlightRolloff(float3 c)
{
    const float knee = 0.80;
    float maxC = max(c.r, max(c.g, c.b));
    if (maxC <= knee)
        return c;
    float3 over   = max(c - knee, 0.0);
    float3 rolled = min(c, knee) + (1.0 - knee) * (1.0 - exp(-over / (1.0 - knee)));
    return rolled;
}

// Pass 7: 2-level HDR clarity sculpting + glossy S-curve + vivid saturation + dark comic ink outlines
float4 Final(EffectInput e)
{
    float inkAmt   = saturate(e.values.y / 100.0);
    float lw       = max(e.values.z, 0.5);
    float detail   = saturate(e.values.w / 100.0);
    float clarity  = saturate(e.values2.x / 100.0);
    float contrast = saturate(e.values2.y / 100.0);
    float sat      = max(e.values2.z / 100.0, 0.0);

    float3 sm     = FetchPass(SPARKY_PASS_SMOOTH2_V, e.uv).rgb;
    float3 blurD1 = FetchPass(SPARKY_PASS_BLUR_D1, e.uv).rgb;
    float3 blurD2 = FetchPass(SPARKY_PASS_BLUR_D2, e.uv).rgb;

    // 1. 2-level local HDR clarity sculpting (medium + wide bright/dark halos) via Overlay/Unsharp mix
    float3 col = sm;
    if (clarity > 0.001)
    {
        float3 diffMed  = clamp(sm - blurD1, -0.35, 0.35);
        float3 diffWide = clamp(sm - blurD2, -0.45, 0.45);
        float3 unsharp  = saturate(col + diffMed * (clarity * 0.70) + diffWide * (clarity * 0.55));

        float3 highPass = saturate(0.5 + (diffMed * 0.65 + diffWide * 0.45) * 0.9);
        float3 sculpted = VcOverlay(unsharp, highPass);
        col = lerp(unsharp, sculpted, clarity * 0.50);

        float2 md = PassTexel() * 1.2;
        float3 microBlur = (FetchPass(SPARKY_PASS_SMOOTH2_V, saturate(e.uv + float2(-md.x, -md.y))).rgb
                          + FetchPass(SPARKY_PASS_SMOOTH2_V, saturate(e.uv + float2( md.x, -md.y))).rgb
                          + FetchPass(SPARKY_PASS_SMOOTH2_V, saturate(e.uv + float2(-md.x,  md.y))).rgb
                          + FetchPass(SPARKY_PASS_SMOOTH2_V, saturate(e.uv + float2( md.x,  md.y))).rgb) * 0.25;
        float3 microDiff = clamp(sm - microBlur, -0.25, 0.25);
        col += microDiff * (clarity * 0.40);
    }
    col = saturate(col);

    // 2. Glossy HDR S-curve contrast + creamy highlight rolloff + saturation
    float3 colLin = SpSrgbToLinear(max(col, 0.0));
    if (contrast > 0.001)
    {
        float toe = contrast * 0.018;
        colLin = max(colLin - toe * (1.0 - saturate(colLin * 4.0)), 0.0);
        colLin = max(SpContrast(colLin, 1.0 + contrast * 0.75, 0.18), 0.0);
    }
    colLin = VcHighlightRolloff(colLin);

    float3 rgb = SpLinearToSrgb(max(colLin, 0.0));
    rgb = saturate(SpSaturation(rgb, sat));

    // 3. Crisp dark comic ink outlines derived from the smoothed image
    if (inkAmt > 0.001)
    {
        float  d  = lw / 1080.0;
        float2 o2 = float2(d / max(e.aspect, 0.001), d);

        float tl = SpLuma(FetchPass(SPARKY_PASS_SMOOTH2_V, saturate(e.uv + float2(-o2.x, -o2.y))).rgb);
        float tt = SpLuma(FetchPass(SPARKY_PASS_SMOOTH2_V, saturate(e.uv + float2( 0.0,  -o2.y))).rgb);
        float tr = SpLuma(FetchPass(SPARKY_PASS_SMOOTH2_V, saturate(e.uv + float2( o2.x, -o2.y))).rgb);
        float ll = SpLuma(FetchPass(SPARKY_PASS_SMOOTH2_V, saturate(e.uv + float2(-o2.x,  0.0))).rgb);
        float rr = SpLuma(FetchPass(SPARKY_PASS_SMOOTH2_V, saturate(e.uv + float2( o2.x,  0.0))).rgb);
        float bl = SpLuma(FetchPass(SPARKY_PASS_SMOOTH2_V, saturate(e.uv + float2(-o2.x,  o2.y))).rgb);
        float bb = SpLuma(FetchPass(SPARKY_PASS_SMOOTH2_V, saturate(e.uv + float2( 0.0,   o2.y))).rgb);
        float br = SpLuma(FetchPass(SPARKY_PASS_SMOOTH2_V, saturate(e.uv + float2( o2.x,  o2.y))).rgb);

        float gx = -tl - 2.0 * ll - bl + tr + 2.0 * rr + br;
        float gy = -tl - 2.0 * tt - tr + bl + 2.0 * bb + br;
        float grad = length(float2(gx, gy)) * 0.25;

        // Dark crevice accent (negative DoG) strengthens eyes, hair strands, and folds
        float crevice = saturate((SpLuma(blurD1) - SpLuma(sm) - 0.04) * 3.5) * 0.35;
        float edge = grad + crevice;

        float th  = lerp(0.28, 0.045, detail);
        float ink = smoothstep(th, th * 1.8 + 0.02, edge);
        rgb = lerp(rgb, rgb * 0.06, saturate(ink * inkAmt));
    }

    rgb = SpDither8(saturate(rgb), SpUvToPixel(e.uv, e.aspect, 1080.0));
    return float4(rgb, e.color.a);
}
