// Aura Edge Glow: Viral inverted-blur phonk / dark aura CC.
// Desaturates to cool silver-sage tones, blends a wide inverted blur via Soft Light + Overlay to darken uniform skies
// and naturally halo every silhouette, then adds soft milky bloom, moody vignette, and misty lifted shadows.
// sparky:multipass
//
// values  : x Aura Strength (%)  y Aura Bloom (%)  z Aura Radius (%)  w Vignette (%)
// values2 : Aura Color (RGBA)
// values3 : x Saturation (%)     y Misty Haze (%)  z Soften (%)

float3 AgSoftLight(float3 b, float3 s)
{
    return (1.0 - 2.0 * s) * b * b + 2.0 * s * b;
}

float3 AgOverlay(float3 b, float3 s)
{
    return lerp(2.0 * b * s, 1.0 - 2.0 * (1.0 - b) * (1.0 - s), step(0.5, b));
}

float3 AgDesatTint(float3 c, float sat)
{
    float3 d = saturate(SpSaturation(c, sat));
    return lerp(d, d * float3(0.95, 1.0, 0.99), saturate(1.0 - sat * 0.6));
}

// Pass 1: 5-tap tent downsample of source + desaturation for the wide inverted-blur pyramid
float4 Prep(EffectInput e)
{
    float  sat = max(e.values3.x / 100.0, 0.0);
    float2 o   = PassTexel() * 0.75;

    float3 s = Fetch(e.uv).rgb * 2.0;
    s += Fetch(saturate(e.uv + float2(-o.x, -o.y))).rgb;
    s += Fetch(saturate(e.uv + float2( o.x, -o.y))).rgb;
    s += Fetch(saturate(e.uv + float2(-o.x,  o.y))).rgb;
    s += Fetch(saturate(e.uv + float2( o.x,  o.y))).rgb;
    return float4(AgDesatTint(s / 6.0, sat), 1.0);
}

// Passes 2, 3, 7: 5-tap Dual Kawase downsample
float4 Down(EffectInput e)
{
    float  spread = clamp(e.values.z / 50.0, 0.3, 3.0);
    float2 o      = 0.75 * PassTexel() * spread;

    float3 s = Fetch(e.uv).rgb * 4.0;
    s += Fetch(saturate(e.uv + float2(-o.x, -o.y))).rgb;
    s += Fetch(saturate(e.uv + float2( o.x, -o.y))).rgb;
    s += Fetch(saturate(e.uv + float2(-o.x,  o.y))).rgb;
    s += Fetch(saturate(e.uv + float2( o.x,  o.y))).rgb;
    return float4(s / 8.0, 1.0);
}

// Pass 4: 8-tap Dual Kawase upsample of down2 blended 75% down2_up + 25% down1
float4 UpInv(EffectInput e)
{
    float  spread = clamp(e.values.z / 50.0, 0.3, 3.0);
    float2 o      = PassTexel() * spread;

    float3 s = 0.0;
    s += Fetch(saturate(e.uv + float2(-2.0 * o.x,  0.0))).rgb;
    s += Fetch(saturate(e.uv + float2( 2.0 * o.x,  0.0))).rgb;
    s += Fetch(saturate(e.uv + float2( 0.0, -2.0 * o.y))).rgb;
    s += Fetch(saturate(e.uv + float2( 0.0,  2.0 * o.y))).rgb;
    s += Fetch(saturate(e.uv + float2(-o.x, -o.y))).rgb * 2.0;
    s += Fetch(saturate(e.uv + float2( o.x, -o.y))).rgb * 2.0;
    s += Fetch(saturate(e.uv + float2(-o.x,  o.y))).rgb * 2.0;
    s += Fetch(saturate(e.uv + float2( o.x,  o.y))).rgb * 2.0;

    float3 wide = (s / 12.0) * 0.75 + FetchPass(SPARKY_PASS_DOWN1, e.uv).rgb * 0.25;
    return float4(saturate(wide), 1.0);
}

// Pass 5: Softened desaturated base blended with inverted wide blur via Soft Light + Overlay
float4 HdrBase(EffectInput e)
{
    float auraStrength = saturate(e.values.x / 100.0);
    float sat          = max(e.values3.x / 100.0, 0.0);
    float soften       = saturate(e.values3.z / 100.0);

    float3 center = Fetch(e.uv).rgb;
    float2 o      = PassTexel() * 1.35;
    float3 avg5   = (center
                   + Fetch(saturate(e.uv + float2(-o.x,  0.0))).rgb
                   + Fetch(saturate(e.uv + float2( o.x,  0.0))).rgb
                   + Fetch(saturate(e.uv + float2( 0.0, -o.y))).rgb
                   + Fetch(saturate(e.uv + float2( 0.0,  o.y))).rgb) * 0.2;
    float3 base = lerp(center, avg5, soften * 0.55);

    float3 desat    = AgDesatTint(base, sat);
    float3 wideBlur = FetchPass(SPARKY_PASS_UP_INV, e.uv).rgb;
    float3 invBlur  = saturate(1.0 - wideBlur);

    float3 blended = AgSoftLight(desat, invBlur) * 0.5 + AgOverlay(desat, invBlur) * 0.5;
    float3 hdr     = saturate(lerp(desat, blended, auraStrength));
    return float4(hdr, 1.0);
}

// Pass 6: 5-tap downsample of hdr_base extracting soft milky highlights
float4 BloomD1(EffectInput e)
{
    float2 o = 0.75 * PassTexel();
    float3 s = Fetch(e.uv).rgb * 4.0;
    s += Fetch(saturate(e.uv + float2(-o.x, -o.y))).rgb;
    s += Fetch(saturate(e.uv + float2( o.x, -o.y))).rgb;
    s += Fetch(saturate(e.uv + float2(-o.x,  o.y))).rgb;
    s += Fetch(saturate(e.uv + float2( o.x,  o.y))).rgb;

    float3 c  = saturate(s / 8.0);
    float3 hi = pow(saturate((c - 0.32) / 0.68), 1.35);
    return float4(hi, 1.0);
}

// Pass 8: Screen-blend smooth tinted bloom + moody vignette + misty lifted shadows
float4 Final(EffectInput e)
{
    float  bloomAmt = max(e.values.y / 100.0, 0.0);
    float  vigAmt   = saturate(e.values.w / 100.0);
    float4 auraCol  = e.values2;
    float  haze     = saturate(e.values3.y / 100.0);

    float3 hdr = FetchPass(SPARKY_PASS_HDR_BASE, e.uv).rgb;

    // Wide smooth milky bloom (4-tap diagonal tent on bloom_d2 prevents blockiness)
    float2 bo = PassTexel() * 8.0;
    float3 b2 = (FetchPass(SPARKY_PASS_BLOOM_D2, saturate(e.uv + float2(-bo.x, -bo.y))).rgb
               + FetchPass(SPARKY_PASS_BLOOM_D2, saturate(e.uv + float2( bo.x, -bo.y))).rgb
               + FetchPass(SPARKY_PASS_BLOOM_D2, saturate(e.uv + float2(-bo.x,  bo.y))).rgb
               + FetchPass(SPARKY_PASS_BLOOM_D2, saturate(e.uv + float2( bo.x,  bo.y))).rgb) * 0.25;
    float3 b1 = FetchPass(SPARKY_PASS_BLOOM_D1, e.uv).rgb;

    float3 bloom = (b1 * 0.35 + b2 * 0.65) * (saturate(auraCol.rgb) * saturate(auraCol.a));
    float3 outRgb = 1.0 - (1.0 - hdr) * (1.0 - saturate(bloom * bloomAmt * 0.75));

    // Smooth moody vignette
    float2 p   = (e.uv - 0.5) * 2.0;
    float  r2  = dot(p, p);
    float  vig = 1.0 - vigAmt * 0.38 * saturate(r2 * 0.65);
    outRgb *= vig;

    // Misty lifted shadows & compressed brights
    outRgb = lerp(outRgb, 0.14 + outRgb * 0.78, haze);

    outRgb = SpDither8(saturate(outRgb), SpUvToPixel(e.uv, e.aspect, 1080.0));
    return float4(outRgb, e.color.a);
}
