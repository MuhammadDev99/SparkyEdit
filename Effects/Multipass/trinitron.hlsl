// Trinitron CRT Glass: curved glass tube, aperture grille, phosphor halation, bezel.
// values : x Curvature (%)   y Grille (%)   z Phosphor Glow (%)   w Scanlines (%)
// values2: x Glass Glint (%) y Chroma (%)
// sparky:multipass
// sparky:linear

float4 Glow(EffectInput e)
{
    float2 px = PassTexel() * 2.0;
    float3 sum = float3(0.0, 0.0, 0.0);
    float wSum = 0.0;
    [unroll] for (int y = -1; y <= 1; y++)
    {
        [unroll] for (int x = -1; x <= 1; x++)
        {
            float w = exp(-0.35 * (float)(x * x + y * y));
            sum += SpSrgbToLinear(max(Fetch(e.uv + float2(x, y) * px).rgb, 0.0)) * w;
            wSum += w;
        }
    }
    return float4(sum / wSum, 1.0);
}

float4 Final(EffectInput e)
{
    float curv   = (e.values.x / 100.0) * 0.45;
    float grille = saturate(e.values.y / 100.0);
    float glow   = e.values.z / 100.0;
    float scan   = saturate(e.values.w / 100.0);
    float glint  = saturate(e.values2.x / 100.0);
    float chroma = saturate(e.values2.y / 100.0) * 0.004;

    float2 uv = SpBarrel(e.uv, curv, e.aspect);
    float3 src = float3(
        SpSrgbToLinear(max(Fetch(saturate(uv + float2(chroma, 0.0))).rgb, 0.0)).r,
        SpSrgbToLinear(max(Fetch(saturate(uv)).rgb, 0.0)).g,
        SpSrgbToLinear(max(Fetch(saturate(uv - float2(chroma, 0.0))).rgb, 0.0)).b
    );
    float3 hal = FetchPass(SPARKY_PASS_GLOW, saturate(uv)).rgb;
    float3 lin = src + hal * glow * 0.45;

    // Aperture grille RGB slots + horizontal scanlines
    float2 px = SpUvToPixel(uv, e.aspect, 1080.0) / 3.0;
    int sub = (int)floor(SpMod(px.x, 3.0));
    float3 mask = (sub == 0) ? float3(1.4, 0.4, 0.4) : (sub == 1) ? float3(0.4, 1.4, 0.4) : float3(0.4, 0.4, 1.4);
    lin *= lerp(float3(1.0, 1.0, 1.0), mask, grille * 0.65);
    lin *= lerp(1.0, 0.55 + 0.45 * sin(uv.y * 540.0 * 3.14159), scan);

    // Curved glass tube glint & bezel mask
    float2 c = uv - 0.5;
    float glass = pow(saturate(1.0 - length(c - float2(-0.18, -0.22)) * 2.2), 3.0) * glint * 0.12;
    lin += glass;

    float bezel = smoothstep(0.50, 0.48, max(abs(c.x), abs(c.y)));
    lin *= bezel;

    lin = SpTonemapAgx(max(lin, 0.0) * 1.15);
    float3 rgb = SpLinearToSrgb(saturate(lin));
    rgb = SpDither8(rgb, SpUvToPixel(e.uv, e.aspect, 1080.0));
    return float4(rgb, e.color.a);
}
