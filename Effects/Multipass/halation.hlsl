// Film Halation: analog 35mm film base light scatter around high-contrast highlights.
// values : x Threshold (%)   y Intensity (%)   z Spread (%)   w Edge Bias (%)
// values2: x Core Mix (%)    y Hue Shift (deg)
// values3: xyzw Red Tint (linear rgb)
// sparky:multipass
// sparky:linear

float3 HalLin(float3 rgb) { return SpSrgbToLinear(max(rgb, 0.0)); }

float3 HalKnee(float3 c, float threshold)
{
    float br   = max(c.r, max(c.g, c.b));
    float knee = max(threshold * 0.45, 0.02);
    float soft = clamp(br - threshold + knee, 0.0, 2.0 * knee);
    soft       = soft * soft / (4.0 * knee);
    float k    = max(soft, br - threshold) / max(br, 1e-4);
    return c * k;
}

float4 Extract(EffectInput e)
{
    float2 px = PassTexel();
    float3 c  = HalLin(FetchPremul(e.uv).rgb);
    float3 l  = HalLin(FetchPremul(e.uv - float2(px.x * 1.5, 0.0)).rgb);
    float3 r  = HalLin(FetchPremul(e.uv + float2(px.x * 1.5, 0.0)).rgb);
    float3 u  = HalLin(FetchPremul(e.uv - float2(0.0, px.y * 1.5)).rgb);
    float3 d  = HalLin(FetchPremul(e.uv + float2(0.0, px.y * 1.5)).rgb);

    float thr = e.values.x / 100.0;
    float edgeBias = saturate(e.values.w / 100.0);

    float lc = SpLuma(c);
    float grad = max(abs(lc - SpLuma(l)), max(abs(lc - SpLuma(r)), max(abs(lc - SpLuma(u)), abs(lc - SpLuma(d)))));
    float edgeWeight = lerp(1.0, saturate(grad * 3.5 + 0.12), edgeBias);

    float3 hi = HalKnee(c, thr) * edgeWeight;
    float power = SpLuma(hi) * 0.7 + max(hi.r, max(hi.g, hi.b)) * 0.3;
    float3 tint = SpHueRotate(max(e.values3.rgb, 0.0), radians(e.values2.y));
    return float4(power * tint, 1.0);
}

float4 Down(EffectInput e)
{
    float2 o = 0.5 * PassTexel() * (e.values.z / 100.0);
    float3 s = Fetch(e.uv).rgb * 4.0;
    s += Fetch(e.uv + float2(-o.x, -o.y)).rgb;
    s += Fetch(e.uv + float2( o.x, -o.y)).rgb;
    s += Fetch(e.uv + float2(-o.x,  o.y)).rgb;
    s += Fetch(e.uv + float2( o.x,  o.y)).rgb;
    return float4(s / 8.0, 1.0);
}

float4 Up(EffectInput e)
{
    float2 o = PassTexel() * (e.values.z / 100.0);
    float3 s = float3(0.0, 0.0, 0.0);
    s += Fetch(e.uv + float2(-2.0 * o.x, 0.0)).rgb;
    s += Fetch(e.uv + float2( 2.0 * o.x, 0.0)).rgb;
    s += Fetch(e.uv + float2(0.0, -2.0 * o.y)).rgb;
    s += Fetch(e.uv + float2(0.0,  2.0 * o.y)).rgb;
    s += Fetch(e.uv + float2(-o.x, -o.y)).rgb * 2.0;
    s += Fetch(e.uv + float2( o.x, -o.y)).rgb * 2.0;
    s += Fetch(e.uv + float2(-o.x,  o.y)).rgb * 2.0;
    s += Fetch(e.uv + float2( o.x,  o.y)).rgb * 2.0;
    float3 below = FetchPass(SPARKY_PASS_DOWN1, e.uv).rgb + FetchPass(SPARKY_PASS_EXTRACT, e.uv).rgb;
    return float4(s / 12.0 + below * 0.35, 1.0);
}

float4 Final(EffectInput e)
{
    float  intensity = e.values.y / 100.0;
    float  coreMix   = saturate(e.values2.x / 100.0);
    float3 wideHalo  = FetchPass(SPARKY_PASS_UP0, e.uv).rgb;
    float3 coreHalo  = FetchPass(SPARKY_PASS_EXTRACT, e.uv).rgb;
    float3 halo      = lerp(wideHalo, wideHalo * 0.7 + coreHalo * 0.65, coreMix) * intensity;

    float3 lin = HalLin(e.color.rgb);
    float  lum = SpLuma(lin);
    // Film halation shows most vividly in midtones and dark edges around bright sources
    float3 outLin = lin + halo * (1.0 - lum * 0.35) * e.color.a;

    const float shoulder = 0.82;
    float3 over = max(outLin - shoulder, 0.0);
    outLin = min(outLin, shoulder) + (1.0 - shoulder) * (1.0 - exp(-over / (1.0 - shoulder)));

    float3 rgb = SpLinearToSrgb(saturate(outLin));
    rgb = SpDither8(rgb, SpUvToPixel(e.uv, e.aspect, 1080.0));
    return float4(rgb, e.color.a);
}
