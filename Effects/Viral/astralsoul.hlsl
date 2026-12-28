// Astral Soul Out: rising, expanding translucent glowing ghost echo with subtle animated wave warp.
// sparky:multipass
//
// values  : x Ghost Opacity (%)  y Ghost Scale (%)  z Rise Amount (%)  w Wave Speed
// values2 : Aura Color (RGBA)
// values3 : x Ghost Glow (%)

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
    return float4(s / 12.0 + FetchPass(SPARKY_PASS_BLUR_D1, e.uv).rgb * 0.45, 1.0);
}

float4 Final(EffectInput e)
{
    float  opacity   = saturate(e.values.x / 100.0);
    float  scaleAmt  = e.values.y / 100.0;
    float  riseAmt   = e.values.z / 100.0;
    float  waveSpeed = max(e.values.w, 0.0);
    float3 auraCol   = saturate(e.values2.rgb) * saturate(e.values2.a);
    float  glowAmt   = max(e.values3.x / 100.0, 0.0);

    float3 base = Fetch(e.uv).rgb;
    if (opacity < 0.001)
        return float4(base, e.color.a);

    float2 center = float2(0.5, 0.5);
    float  wave   = sin(e.uv.y * 18.0 + e.time * waveSpeed * 3.0) * 0.008 * opacity;
    float2 gUv    = center + (e.uv - center) / (1.0 + scaleAmt) + float2(wave, riseAmt);

    float  inBounds = step(0.0, gUv.x) * step(gUv.x, 1.0) * step(0.0, gUv.y) * step(gUv.y, 1.0);
    float3 ghostSrc = Fetch(saturate(gUv)).rgb;
    float3 ghostBlr = FetchPass(SPARKY_PASS_BLUR_UP, saturate(gUv)).rgb;

    float  gLuma = SpLuma(ghostSrc);
    float3 ghostTint = lerp(ghostSrc, auraCol * (0.35 + gLuma * 0.95), 0.60);
    float3 ghostGlow = ghostBlr * auraCol * (glowAmt * 0.65);

    float3 spirit = saturate(ghostTint * 0.72 + ghostGlow);
    float3 outRgb = SpBlendScreen(base, spirit * (opacity * inBounds));
    outRgb = lerp(outRgb, saturate(outRgb + spirit * 0.18), opacity * inBounds * 0.45);

    outRgb = SpDither8(saturate(outRgb), SpUvToPixel(e.uv, e.aspect, 1080.0));
    return float4(outRgb, e.color.a);
}
