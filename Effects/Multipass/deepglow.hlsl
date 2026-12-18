// Deep Exponential Glow: inverse-square multi-octave HDR glow.
// values : xyzw Tint
// values2: x Threshold (%)   y Exposure (%)   z Radius (%)   w Chromatic (%)
// values3: x Core Weight (%)
// sparky:multipass
// sparky:linear

float4 Bright(EffectInput e)
{
    float2 h = 0.5 * PassTexel();
    float3 a = SpSrgbToLinear(max(FetchPremul(e.uv + float2(-h.x, -h.y)).rgb, 0.0));
    float3 b = SpSrgbToLinear(max(FetchPremul(e.uv + float2( h.x, -h.y)).rgb, 0.0));
    float3 c = SpSrgbToLinear(max(FetchPremul(e.uv + float2(-h.x,  h.y)).rgb, 0.0));
    float3 d = SpSrgbToLinear(max(FetchPremul(e.uv + float2( h.x,  h.y)).rgb, 0.0));
    float wa = SpKarisWeight(a), wb = SpKarisWeight(b), wc = SpKarisWeight(c), wd = SpKarisWeight(d);
    float3 m = (a * wa + b * wb + c * wc + d * wd) / (wa + wb + wc + wd);

    float thr = e.values2.x / 100.0;
    float br  = max(m.r, max(m.g, m.b));
    float knee = max(thr * 0.45, 0.02);
    float soft = clamp(br - thr + knee, 0.0, 2.0 * knee);
    soft = soft * soft / (4.0 * knee);
    float k = max(soft, br - thr) / max(br, 1e-4);
    return float4(m * k, 1.0);
}

float4 Down(EffectInput e)
{
    float2 o = 0.5 * PassTexel() * (e.values2.z / 100.0);
    float3 s = Fetch(e.uv).rgb * 4.0;
    s += Fetch(e.uv + float2(-o.x, -o.y)).rgb;
    s += Fetch(e.uv + float2( o.x, -o.y)).rgb;
    s += Fetch(e.uv + float2(-o.x,  o.y)).rgb;
    s += Fetch(e.uv + float2( o.x,  o.y)).rgb;
    return float4(s / 8.0, 1.0);
}

float4 Up(EffectInput e)
{
    float2 o = PassTexel() * (e.values2.z / 100.0);
    float3 s = (
        Fetch(e.uv + float2(-o.x, -o.y)).rgb +
        Fetch(e.uv + float2( o.x, -o.y)).rgb +
        Fetch(e.uv + float2(-o.x,  o.y)).rgb +
        Fetch(e.uv + float2( o.x,  o.y)).rgb
    ) * 0.25;
    float3 oct1 = FetchPass(SPARKY_PASS_D1, e.uv).rgb * 0.55;
    float3 oct2 = FetchPass(SPARKY_PASS_D2, e.uv).rgb * 0.75;
    return float4(s + oct1 + oct2, 1.0);
}

float4 Final(EffectInput e)
{
    float expAmt = e.values2.y / 100.0;
    float chroma = saturate(e.values2.w / 100.0) * 0.008;
    float coreW  = saturate(e.values3.x / 100.0);

    float3 wide = float3(
        FetchPass(SPARKY_PASS_U1, saturate(e.uv + float2( chroma, 0.0))).r,
        FetchPass(SPARKY_PASS_U1, e.uv).g,
        FetchPass(SPARKY_PASS_U1, saturate(e.uv - float2( chroma, 0.0))).b
    );
    float3 core = FetchPass(SPARKY_PASS_BRIGHT, e.uv).rgb;
    float3 glow = (wide * 0.65 + core * coreW * 0.75) * expAmt * SpSrgbToLinear(max(e.values.rgb, 0.0));

    float3 lin = SpSrgbToLinear(max(e.color.rgb, 0.0)) + glow * e.color.a;
    lin = SpTonemapAgx(max(lin, 0.0) * 1.15);

    float3 rgb = SpLinearToSrgb(saturate(lin));
    rgb = SpDither8(rgb, SpUvToPixel(e.uv, e.aspect, 1080.0));
    return float4(rgb, e.color.a);
}
