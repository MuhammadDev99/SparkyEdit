// Angel Soft Glow: wide dreamy pastel-white Orton highlight glow + soft-focus + airy lift + champagne/rose tint + subtle glint.
// sparky:multipass
//
// values  : x Angel Glow (%)  y Glow Radius (%)  z Soft Focus (%)  w Airy Lift (%)
// values2 : Tint Color (RGBA)
// values3 : x Warmth (%)

float3 AngLinearTap(float2 uv)
{
    float4 s = Fetch(saturate(uv));
    return SpSrgbToLinear(max(s.rgb, 0.0)) * s.a;
}

float4 Bright(EffectInput e)
{
    float2 h = 0.5 * PassTexel();
    float3 a = AngLinearTap(e.uv + float2(-h.x, -h.y));
    float3 b = AngLinearTap(e.uv + float2( h.x, -h.y));
    float3 c = AngLinearTap(e.uv + float2(-h.x,  h.y));
    float3 d = AngLinearTap(e.uv + float2( h.x,  h.y));
    float wa = SpKarisWeight(a);
    float wb = SpKarisWeight(b);
    float wc = SpKarisWeight(c);
    float wd = SpKarisWeight(d);
    float3 m = (a * wa + b * wb + c * wc + d * wd) / max(wa + wb + wc + wd, 0.0001);

    float br = max(m.r, max(m.g, m.b));
    float k  = saturate((br - 0.14) / 0.86);
    return float4(m * k + m * 0.18, 1.0);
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
    return float4(s / 12.0 + FetchPass(SPARKY_PASS_DOWN1, e.uv).rgb * 0.72, 1.0);
}

float4 Final(EffectInput e)
{
    float  glowAmt = max(e.values.x / 100.0, 0.0);
    float  softAmt = saturate(e.values.z / 100.0);
    float  liftAmt = saturate(e.values.w / 100.0);
    float3 tintCol = saturate(e.values2.rgb) * saturate(e.values2.a);
    float  warmth  = e.values3.x / 100.0;

    float3 center = Fetch(e.uv).rgb;
    float2 sd = PassTexel() * 1.8;
    float3 soft = (center * 2.0
                 + Fetch(saturate(e.uv + float2(-sd.x, -sd.y))).rgb
                 + Fetch(saturate(e.uv + float2( sd.x, -sd.y))).rgb
                 + Fetch(saturate(e.uv + float2(-sd.x,  sd.y))).rgb
                 + Fetch(saturate(e.uv + float2( sd.x,  sd.y))).rgb) / 6.0;
    float3 base = lerp(center, soft, softAmt * 0.75);

    // Subtle 4-point specular glint on very bright highlights
    float2 gd = PassTexel() * 5.0;
    float3 glint = max(FetchPass(SPARKY_PASS_BRIGHT, saturate(e.uv + float2( gd.x, 0.0))).rgb
                     + FetchPass(SPARKY_PASS_BRIGHT, saturate(e.uv + float2(-gd.x, 0.0))).rgb
                     + FetchPass(SPARKY_PASS_BRIGHT, saturate(e.uv + float2(0.0,  gd.y))).rgb
                     + FetchPass(SPARKY_PASS_BRIGHT, saturate(e.uv + float2(0.0, -gd.y))).rgb - 1.2, 0.0) * 0.14;

    float3 baseLin = SpSrgbToLinear(max(base, 0.0));
    float3 tintLin = SpSrgbToLinear(tintCol);

    float3 gCore = FetchPass(SPARKY_PASS_BRIGHT, e.uv).rgb;
    float3 gWide = FetchPass(SPARKY_PASS_UP1, e.uv).rgb;
    float3 glowLin = (gCore * 0.40 + gWide * 0.90 + glint) * tintLin * (glowAmt * 0.72);

    // Dreamy Orton soft-light lift + linear bloom
    float3 orton = SpBlendSoftLight(saturate(SpLinearToSrgb(baseLin)), saturate(SpLinearToSrgb(glowLin)));
    baseLin = lerp(baseLin, SpSrgbToLinear(orton), saturate(glowAmt * 0.30)) + glowLin * 0.78;

    // Creamy highlight rolloff
    float maxC = max(baseLin.r, max(baseLin.g, baseLin.b));
    if (maxC > 0.78)
    {
        float3 over = max(baseLin - 0.78, 0.0);
        baseLin = min(baseLin, 0.78) + 0.22 * (1.0 - exp(-over / 0.22));
    }

    float3 rgb = SpLinearToSrgb(max(baseLin, 0.0));

    // Warm champagne/rose tint + airy lifted shadows
    rgb = saturate(rgb * float3(1.0 + warmth * 0.10, 1.0 + warmth * 0.02, 1.0 - warmth * 0.08));
    rgb = lerp(rgb, 0.09 + rgb * 0.91, liftAmt);

    rgb = SpDither8(saturate(rgb), SpUvToPixel(e.uv, e.aspect, 1080.0));
    return float4(rgb, e.color.a);
}
