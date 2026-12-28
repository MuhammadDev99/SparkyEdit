// VHS Dreamcore: hazy Pro-Mist bloom + blurred horizontal VHS chroma bleed + tracking wobble + scanlines + nostalgic warmth + grain.
// sparky:multipass
//
// values  : x Dream Glow (%)  y Chroma Bleed (%)  z Tape Wobble (%)  w Scanlines (%)
// values2 : x Grain (%)       y Warmth (%)

float4 GlowD1(EffectInput e)
{
    float2 o = 0.75 * PassTexel();
    float3 s = Fetch(e.uv).rgb * 4.0;
    s += Fetch(saturate(e.uv + float2(-o.x, -o.y))).rgb;
    s += Fetch(saturate(e.uv + float2( o.x, -o.y))).rgb;
    s += Fetch(saturate(e.uv + float2(-o.x,  o.y))).rgb;
    s += Fetch(saturate(e.uv + float2( o.x,  o.y))).rgb;
    float3 c = s / 8.0;
    float3 hi = pow(saturate((c - 0.30) / 0.70), 1.4);
    return float4(hi, 1.0);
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
    return float4(s / 12.0 + FetchPass(SPARKY_PASS_GLOW_D1, e.uv).rgb * 0.65, 1.0);
}

float4 ChromaBlur(EffectInput e)
{
    float bleed = saturate(e.values.y / 100.0);
    float2 dx = float2(PassTexel().x * (2.5 + bleed * 6.0), 0.0);
    float3 acc = 0.0;
    [unroll]
    for (int i = -3; i <= 3; i++)
    {
        acc += Fetch(saturate(e.uv + dx * (float)i)).rgb;
    }
    return float4(acc / 7.0, 1.0);
}

float4 Final(EffectInput e)
{
    float glowAmt  = max(e.values.x / 100.0, 0.0);
    float bleedAmt = saturate(e.values.y / 100.0);
    float wobble   = saturate(e.values.z / 100.0);
    float scanAmt  = saturate(e.values.w / 100.0);
    float grainAmt = saturate(e.values2.x / 100.0);
    float warmth   = e.values2.y / 100.0;

    // Subtle analog tracking wobble
    float band = sin(e.uv.y * 14.0 + e.time * 4.5) * 0.5 + 0.5;
    float jitter = (SpHash12(float2(floor(e.uv.y * 120.0), floor(e.time * 18.0))) - 0.5) * 0.008;
    float xOff = (sin(e.uv.y * 38.0 - e.time * 7.0) * 0.002 + jitter * band) * wobble;
    float2 uvW = saturate(e.uv + float2(xOff, 0.0));

    // Keep luma sharp while smearing & shifting VHS chroma
    float3 sharp = Fetch(uvW).rgb;
    float3 cb    = FetchPass(SPARKY_PASS_CHROMA_BLUR, saturate(uvW + float2(bleedAmt * 0.009, 0.0))).rgb;
    float  ySharp = SpLuma(sharp);
    float  yBlur  = SpLuma(cb);
    float3 col = lerp(sharp, saturate(ySharp + (cb - yBlur)), bleedAmt * 0.90);

    // Warm hazy Pro-Mist bloom
    float3 glow = FetchPass(SPARKY_PASS_GLOW_UP, uvW).rgb;
    float3 glowTint = float3(1.06, 0.97, 0.92);
    col = SpBlendScreen(col, saturate(glow * glowTint * glowAmt * 0.65));

    // Nostalgic warm-magenta dreamcore grade + soft lifted shadows
    col = saturate(col * float3(1.0 + warmth * 0.14, 1.0 + warmth * 0.03, 1.0 - warmth * 0.12));
    col = lerp(col, 0.05 + col * 0.92, 0.35);

    // Faint CRT scanlines
    if (scanAmt > 0.001)
    {
        float scan = sin(e.uv.y * 1080.0 * 3.1415926) * 0.5 + 0.5;
        col *= 1.0 - scan * scanAmt * 0.22;
    }

    // Fine animated film grain
    if (grainAmt > 0.001)
    {
        float2 px = SpUvToPixel(e.uv, e.aspect, 1080.0);
        float g = SpHash13(float3(px, floor(e.time * 24.0))) - 0.5;
        col = saturate(col + g * grainAmt * 0.10);
    }

    col = SpDither8(saturate(col), SpUvToPixel(e.uv, e.aspect, 1080.0));
    return float4(col, e.color.a);
}
