// Phonk Bass Impact: beat-drop radial zoom punch + chromatic RGB split + 10-tap zoom blur + flash + micro-shake.
// values  : x Impact (%)  y RGB Split (%)  z Zoom Blur (%)  w Flash (%)
// values2 : x Shake (%)   y Auto BPM

float4 Effect(EffectInput e)
{
    float impact = saturate(e.values.x / 100.0);
    float rgbAmt = saturate(e.values.y / 100.0);
    float blurAmt = saturate(e.values.z / 100.0);
    float flashAmt = saturate(e.values.w / 100.0);
    float shakeAmt = saturate(e.values2.x / 100.0);
    float bpm = max(e.values2.y, 0.0);

    float env = 1.0;
    if (bpm > 1.0)
    {
        float phase = frac(e.time * bpm / 60.0);
        env = pow(saturate(1.0 - phase), 3.0);
    }

    float power = impact * env;
    if (power < 0.001)
        return e.color;

    // Micro-shake offset
    float tKey = floor(e.time * 48.0);
    float2 jitter = (SpHash22(float2(tKey, tKey * 1.37)) - 0.5) * 2.0 * (shakeAmt * power * 0.022);

    // Radial zoom punch
    float2 center = float2(0.5, 0.5);
    float2 d = e.uv - center;
    float zoom = 1.0 + power * 0.14;
    float2 uvBase = center + d / zoom + jitter;

    // 10-tap radial zoom blur
    float blurLen = blurAmt * power * 0.12;
    float3 acc = 0.0;
    [unroll]
    for (int i = 0; i < 10; i++)
    {
        float fi = (float)i / 9.0;
        float sc = 1.0 + fi * blurLen;
        acc += Fetch(saturate(center + (uvBase - center) / sc)).rgb;
    }
    float3 col = acc * 0.1;

    // Chromatic RGB radial edge split
    float ca = rgbAmt * power * 0.032;
    if (ca > 0.0005)
    {
        float2 dir = d * ca;
        float r = Fetch(saturate(uvBase + dir)).r;
        float b = Fetch(saturate(uvBase - dir)).b;
        col.r = lerp(col.r, r, 0.85);
        col.b = lerp(col.b, b, 0.85);
    }

    // High-contrast exposure flash
    float flash = flashAmt * power;
    col = SpContrast(col, 1.0 + flash * 0.65, 0.45);
    col = col * (1.0 + flash * 0.95) + flash * 0.10;

    col = SpDither8(saturate(col), SpUvToPixel(e.uv, e.aspect, 1080.0));
    return float4(col, e.color.a);
}
