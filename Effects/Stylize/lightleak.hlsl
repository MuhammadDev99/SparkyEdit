// Light Leak (Stage 04, image sets): film light leaks from the built-in HDR plate set `leaks` (Resources/EffectTextures/leaks: 6 plates, 16 bit, linear light, a file's 1.0 is 4 times white: "gain": 4 in the .speffect).
// Two plates cross-fade over time and wander slowly, so the leak is never the same twice. The light is EXPOSED onto the picture, 1 - (1 - picture) * exp(-light): the picture is never clipped flat,
// bright leaks roll towards white, Amount 0 is the picture untouched. Pointwise (no Fetch): it fuses into the pass in front of it. A missing set is a 1x1 array and the effect then changes nothing.
// Parameters (see lightleak.speffect): values.x = Amount %, .y = Speed (plates per second), .z = Drift, .w = Zoom %, values2 = Tint (linear colour), values3.x = Plate (0 = cycle, 1..6 = hold that plate).

float4 Effect(EffectInput e)
{
    float amount = max(e.values.x, 0.0) / 100.0;
    if (amount <= 0.0)
        return e.color;

    float  speed = max(e.values.y, 0.0);
    float  drift = e.values.z;
    float  zoom  = max(e.values.w, 10.0) / 100.0;
    float3 tint  = max(e.values2.rgb, 0.0);
    int    hold  = (int)(e.values3.x + 0.5);

    int count = max((int)SpTexSlices(SPARKY_TEX_LEAKS), 1);
    float phase = e.time * speed;
    int   i0    = (int)floor(phase);
    float mixAB = SpSmootherstep(0.0, 1.0, phase - floor(phase));
    int a = ((i0 % count) + count) % count;
    int b = (a + 1) % count;
    if (hold > 0)
    {
        a = clamp(hold - 1, 0, count - 1);
        b = a;
        mixAB = 0.0;
    }

    // cover fit: the plate keeps its own aspect, the picture sees the middle of it (the plates are soft, a stretch would not show, a crop looks the same on any picture shape)
    float2 size = FxTexSize(SPARKY_TEX_LEAKS);
    float  pa   = size.x / max(size.y, 1.0);
    float2 fit  = e.aspect > pa ? float2(1.0, pa / e.aspect) : float2(e.aspect / pa, 1.0);
    float2 uv   = (e.uv - 0.5) * fit / zoom + 0.5;

    float2 wanderA = drift * 0.25 * float2(sin(e.time * 0.21 + a * 1.7), cos(e.time * 0.17 + a * 2.3));
    float2 wanderB = drift * 0.25 * float2(sin(e.time * 0.21 + b * 1.7), cos(e.time * 0.17 + b * 2.3));
    float3 la = FxTexLod(SPARKY_TEX_LEAKS, uv + wanderA, a, 0.0).rgb;
    float3 lb = FxTexLod(SPARKY_TEX_LEAKS, uv + wanderB, b, 0.0).rgb;

    float  breathe = 0.8 + 0.2 * sin(e.time * 1.3 + a);
    float3 light   = lerp(la, lb, mixAB) * tint * amount * breathe;   // linear light, already scaled by the set's gain

    float3 lin = SpSrgbToLinear(saturate(e.color.rgb));
    float3 outLin = 1.0 - (1.0 - lin) * exp(-light);                  // film like exposure: monotone, never above 1, identity for light = 0
    float3 rgb = SpLinearToSrgb(outLin);
    rgb = SpDither8(rgb, SpUvToPixel(e.uv, e.aspect, 1080.0));
    return float4(saturate(rgb), e.color.a);
}
