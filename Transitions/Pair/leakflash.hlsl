// Leak Flash (PAIR transition, image set `leaks`): a plate of the built-in HDR set (Resources/EffectTextures/leaks, 6 plates, 16 bit linear light, "gain": 4) swells over the canvas, the clips are cut inside the flash and the light drains away.
// k = the flash envelope: 0 at both ends, 1 at the peak. The light is EXPOSED onto the picture, 1 - (1 - picture) * exp(-light), so it can reach white without clipping flat, and it is exactly 0 at progress 0 and 1:
// progress 0 is the leaving clip and progress 1 the arriving clip.
// Parameters (see leakflash.sptrans): t.values.x = Intensity, .y = Whiteout, .z = Slide (how far the plate travels), .w = Plate (0 = by the seed, 1..6 = hold that plate).
float4 Transition(PairInput t)
{
    float p     = saturate(t.progress);
    float inten = max(t.values.x, 0.0);
    float white = saturate(t.values.y);
    float slide = saturate(t.values.z);
    int   hold  = (int)(t.values.w + 0.5);

    float k   = SpPulse(0.5, 0.5, p);
    k = k * k * (3.0 - 2.0 * k);                              // smoothstep: eases in and out, 0 and 1 stay put
    float cut = SpSmootherstep(0.40, 0.60, p);                // the cut sits inside the flash

    float4 a = FetchFrom(t.uv);
    float4 b = FetchTo(t.uv);
    float4 o = SpUnpremul(SpPremul(a) * (1.0 - cut) + SpPremul(b) * cut);
    if (k <= 0.0)
        return o;                                              // exactly the leaving clip at 0 and the arriving clip at 1 (no colour space round trip)

    int    count = max((int)SpTexSlices(SPARKY_TEX_LEAKS), 1);
    int    slice = hold > 0 ? clamp(hold - 1, 0, count - 1) : min((int)floor(t.seed * count), count - 1);
    float2 size  = FxTexSize(SPARKY_TEX_LEAKS);
    float  pa    = size.x / max(size.y, 1.0);
    float2 fit   = t.aspect > pa ? float2(1.0, pa / t.aspect) : float2(t.aspect / pa, 1.0);
    float2 uv    = (t.uv - 0.5) * fit + 0.5;
    uv.x += (p - 0.5) * slide * 0.6;                           // the leak travels while it swells
    float3 plate = size.x > 1.5 ? FxTexLod(SPARKY_TEX_LEAKS, uv, slice, 0.0).rgb
                                : float3(1.0, 0.55, 0.25) * (0.4 + 1.2 * SpFbm(t.uv * 2.0 + t.seed * 7.0, 3));   // no plate loaded: a soft warm cloud

    float3 light = plate * inten * k * (1.0 + 3.0 * k);        // the plate itself, growing faster than the envelope
    light += float3(1.0, 0.92, 0.8) * (white * 6.0 * k * k * k * k);   // the whiteout: only near the peak
    float3 lin = SpSrgbToLinear(saturate(o.rgb));
    o.rgb = SpLinearToSrgb(1.0 - (1.0 - lin) * exp(-light));
    o.a   = max(o.a, saturate(k * white));
    return o;
}
