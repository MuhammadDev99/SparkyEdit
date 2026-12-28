// Dark Sigma CC: deep crushed obsidian blacks + steel-blue shadows + metallic local clarity + dark vignette.
// sparky:multipass
//
// values  : x Darkness (%)  y Clarity (%)  z Cold Tone (%)  w Desaturate (%)
// values2 : x Vignette (%)  y Contrast (%)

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
    return float4(s / 12.0 * 0.65 + FetchPass(SPARKY_PASS_BLUR_D1, e.uv).rgb * 0.35, 1.0);
}

float4 Final(EffectInput e)
{
    float darkness = saturate(e.values.x / 100.0);
    float clarity  = saturate(e.values.y / 100.0);
    float cold     = saturate(e.values.z / 100.0);
    float desat    = saturate(e.values.w / 100.0);
    float vigAmt   = saturate(e.values2.x / 100.0);
    float contrast = saturate(e.values2.y / 100.0);

    float3 src = Fetch(e.uv).rgb;
    float3 blr = FetchPass(SPARKY_PASS_BLUR_UP, e.uv).rgb;

    // Metallic local clarity
    float3 diff = clamp(src - blr, -0.35, 0.35);
    float3 col  = saturate(src + diff * (clarity * 0.95));

    // Desaturate muted midtones
    col = saturate(SpSaturation(col, 1.0 - desat * 0.85));

    // Linear moody grade: deep crushed blacks + contrast + steel-blue shadows + cool silver highlights
    float3 lin = SpSrgbToLinear(max(col, 0.0));
    lin *= lerp(1.0, 0.48, darkness);
    lin = max(SpContrast(lin, 1.0 + contrast * 0.95, 0.14), 0.0);

    float lum = SpLuma(lin);
    float shMask = saturate(1.0 - lum * 2.5);
    float hiMask = saturate((lum - 0.35) / 0.65);
    lin = lerp(lin, lin * float3(0.76, 0.90, 1.15), shMask * cold * 0.85);
    lin = lerp(lin, lin * float3(0.95, 1.00, 1.06), hiMask * cold * 0.45);

    // Subtle filmic toe crush + highlight rolloff
    float toe = darkness * 0.02;
    lin = max(lin - toe * (1.0 - saturate(lum * 4.0)), 0.0);
    float maxC = max(lin.r, max(lin.g, lin.b));
    if (maxC > 0.82)
    {
        float3 over = max(lin - 0.82, 0.0);
        lin = min(lin, 0.82) + 0.18 * (1.0 - exp(-over / 0.18));
    }

    float3 rgb = SpLinearToSrgb(max(lin, 0.0));

    // Dark edge vignette
    float2 p = (e.uv - 0.5) * 2.0;
    float  vig = 1.0 - vigAmt * 0.55 * saturate(dot(p, p) * 0.58);
    rgb *= vig;

    rgb = SpDither8(saturate(rgb), SpUvToPixel(e.uv, e.aspect, 1080.0));
    return float4(rgb, e.color.a);
}
