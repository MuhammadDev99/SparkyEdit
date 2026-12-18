// CCTV Security Cam: fisheye, macroblock compression, scanlines, REC dot, vignette.
// values : xyzw Tint
// values2: x Compression (%)   y Scanlines (%)   z Noise (%)   w Fisheye (%)
// values3: x Color Retain (%)  y REC Dot (0/1)   z Vignette (%)
// sparky:frame

float4 Effect(EffectInput e)
{
    float comp   = saturate(e.values2.x / 100.0);
    float scan   = saturate(e.values2.y / 100.0);
    float noise  = saturate(e.values2.z / 100.0);
    float fish   = (e.values2.w / 100.0) * 0.9;
    float colRet = saturate(e.values3.x / 100.0);
    float recOn  = e.values3.y;
    float vig    = saturate(e.values3.z / 100.0);

    float2 uv = SpBarrel(e.uv, fish, e.aspect);
    // Subtle macroblock quantization
    float2 blockRes = float2(160.0 * max(e.aspect, 0.1), 160.0);
    float2 qUv = lerp(uv, (floor(uv * blockRes) + 0.5) / blockRes, comp * 0.65);

    float3 src = Fetch(saturate(qUv)).rgb;
    float  luma = SpLuma(src);
    float3 mono = luma * e.values.rgb;
    float3 col  = lerp(mono, src * e.values.rgb, colRet);

    float sl = lerp(1.0, 0.65 + 0.35 * sin(uv.y * 360.0), scan);
    col *= sl;

    float n = (SpIgn(SpUvToPixel(uv, e.aspect, 1080.0) + floor(e.time * 24.0) * 17.0) - 0.5) * 0.16 * noise;
    col = saturate(col + n);
    col *= SpVignette(e.uv, e.aspect, vig * 0.85, 0.45);

    // Blinking red REC dot in top-left corner
    if (recOn > 0.5)
    {
        float blink = step(0.45, frac(e.time * 1.0));
        float2 rp = (e.uv - float2(0.06, 0.08)) * float2(e.aspect, 1.0);
        float  dotM = (1.0 - smoothstep(0.015, 0.020, length(rp))) * blink;
        col = lerp(col, float3(1.0, 0.12, 0.12), dotM);
    }

    return float4(col, e.color.a);
}
