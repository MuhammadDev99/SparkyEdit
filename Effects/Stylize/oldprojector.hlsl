// Silent Film Projector: scratches, dust, lamp flicker, gate jitter, sepia, vignette.
// values : x Scratches (%)   y Dust (%)   z Flicker (%)   w Jitter (%)
// values2: x Sepia (%)       y Vignette (%)   z Grain (%)   w Speed (%)
// sparky:frame

float4 Effect(EffectInput e)
{
    float scratchAmt = saturate(e.values.x / 100.0);
    float dustAmt    = saturate(e.values.y / 100.0);
    float flickAmt   = saturate(e.values.z / 100.0);
    float jitterAmt  = saturate(e.values.w / 100.0);
    float sepiaAmt   = saturate(e.values2.x / 100.0);
    float vigAmt     = saturate(e.values2.y / 100.0);
    float grainAmt   = saturate(e.values2.z / 100.0);
    float spd        = e.values2.w / 100.0;

    float frameT = floor(e.time * 18.0 * spd);
    float2 weave = (SpHash22(float2(frameT, 3.1)) - 0.5) * 0.009 * jitterAmt;
    float2 uv = saturate(e.uv + weave);

    float3 col = Fetch(uv).rgb;
    float luma = SpLuma(col);
    float3 sepiaCol = float3(luma * 1.08, luma * 0.88, luma * 0.64);
    col = lerp(col, sepiaCol, sepiaAmt);

    // Projector lamp flicker
    float flick = 1.0 - flickAmt * 0.25 * SpHash11(frameT * 1.7);
    col *= flick;

    // Vertical film scratches
    float sx = floor(uv.x * 260.0);
    float sRnd = SpHash12(float2(sx, floor(frameT * 0.25)));
    float scratch = step(1.0 - 0.025 * scratchAmt, sRnd) * (0.45 + 0.55 * SpPerlin(float2(uv.y * 12.0, frameT)));
    col = saturate(col + scratch * 0.55);

    // Random dust specks
    float2 dp = uv * float2(28.0 * e.aspect, 28.0);
    float2 did = floor(dp);
    float2 df  = frac(dp) - 0.5;
    float  dh  = SpHash12(did + frameT * 7.3);
    float  dMask = step(1.0 - 0.04 * dustAmt, dh) * (1.0 - smoothstep(0.05, 0.18, length(df)));
    col *= (1.0 - dMask * 0.75);

    // Grain & vignette
    float g = (SpIgn(SpUvToPixel(uv, e.aspect, 1080.0) + frameT * 13.0) - 0.5) * 0.14 * grainAmt;
    col = saturate(col + g);
    col *= SpVignette(uv, e.aspect, vigAmt * 0.85, 0.55);

    return float4(col, e.color.a);
}
