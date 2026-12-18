// Black Pro-Mist: creamy highlight veil + gentle shadow lift with micro-contrast retention.
// values : x Strength (%)   y Highlight Bloom (%)   z Shadow Lift (%)   w Spread (%)
// values2: x Warmth (%)     y Contrast Keep (%)
// sparky:multipass
// sparky:linear

float3 MistLin(float3 rgb) { return SpSrgbToLinear(max(rgb, 0.0)); }

float4 Soft(EffectInput e)
{
    float2 h = 0.5 * PassTexel();
    float3 m = (
        MistLin(FetchPremul(e.uv + float2(-h.x, -h.y)).rgb) +
        MistLin(FetchPremul(e.uv + float2( h.x, -h.y)).rgb) +
        MistLin(FetchPremul(e.uv + float2(-h.x,  h.y)).rgb) +
        MistLin(FetchPremul(e.uv + float2( h.x,  h.y)).rgb)
    ) * 0.25;
    float lum = SpLuma(m);
    float hiWeight = smoothstep(0.18, 0.85, lum);
    return float4(m * (0.25 + 0.95 * hiWeight), 1.0);
}

float4 Down(EffectInput e)
{
    float2 o = 0.5 * PassTexel() * (e.values.w / 100.0);
    float3 s = Fetch(e.uv).rgb * 4.0;
    s += Fetch(e.uv + float2(-o.x, -o.y)).rgb;
    s += Fetch(e.uv + float2( o.x, -o.y)).rgb;
    s += Fetch(e.uv + float2(-o.x,  o.y)).rgb;
    s += Fetch(e.uv + float2( o.x,  o.y)).rgb;
    return float4(s / 8.0, 1.0);
}

float4 Up(EffectInput e)
{
    float2 o = PassTexel() * (e.values.w / 100.0);
    float3 s = float3(0.0, 0.0, 0.0);
    s += Fetch(e.uv + float2(-2.0 * o.x, 0.0)).rgb;
    s += Fetch(e.uv + float2( 2.0 * o.x, 0.0)).rgb;
    s += Fetch(e.uv + float2(0.0, -2.0 * o.y)).rgb;
    s += Fetch(e.uv + float2(0.0,  2.0 * o.y)).rgb;
    s += Fetch(e.uv + float2(-o.x, -o.y)).rgb * 2.0;
    s += Fetch(e.uv + float2( o.x, -o.y)).rgb * 2.0;
    s += Fetch(e.uv + float2(-o.x,  o.y)).rgb * 2.0;
    s += Fetch(e.uv + float2( o.x,  o.y)).rgb * 2.0;
    float3 below = FetchPass(SPARKY_PASS_DOWN1, e.uv).rgb;
    return float4(s / 12.0 + below * 0.4, 1.0);
}

float4 Final(EffectInput e)
{
    float strength = e.values.x / 100.0;
    float hiBloom  = e.values.y / 100.0;
    float lift     = saturate(e.values.z / 100.0) * 0.06;
    float warmth   = e.values2.x / 100.0;
    float keep     = saturate(e.values2.y / 100.0);

    float3 lin  = MistLin(e.color.rgb);
    float3 wide = FetchPass(SPARKY_PASS_UP1, e.uv).rgb;
    float3 tight = FetchPass(SPARKY_PASS_SOFT, e.uv).rgb;
    float3 mist = lerp(wide, tight, 0.28);

    mist.r *= 1.0 + warmth * 0.25;
    mist.b *= 1.0 - warmth * 0.22;

    // Preserve local contrast while veiling highlights
    float3 veiled = lerp(lin, mist, saturate(strength * 0.42)) + mist * hiBloom * strength * 0.55;
    float  lum    = SpLuma(lin);
    veiled += lift * (1.0 - smoothstep(0.0, 0.35, lum)) * strength;
    veiled = lerp(veiled, veiled + (lin - tight) * 0.25, keep);

    veiled = SpTonemapAgx(max(veiled, 0.0) * 1.15);
    float3 rgb = SpLinearToSrgb(saturate(veiled));
    rgb = SpDither8(rgb, SpUvToPixel(e.uv, e.aspect, 1080.0));
    return float4(rgb, e.color.a);
}
