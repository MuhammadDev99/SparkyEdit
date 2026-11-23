// Film Look (Stage 04, image sets): three built-in sets in ONE effect.
//   luts   Resources/EffectTextures/luts   six 33 grid .cube looks (file name order: bleachbypass, coldnight, fadedprint, monocontrast, tealorange, warmfilm), SpLutAt
//   grain  Resources/EffectTextures/grain  8 tileable 35mm grain plates (gray, centred on 0.5): one plate per film frame, a random offset each frame, SpTexWrap (no seam)
//   dust   Resources/EffectTextures/dust   6 plates of specks, hairs and scratches (bright on black): one per film frame, flipped and shifted at random
// The gate weave moves the picture by a fraction of a percent, so the effect calls Fetch and is a pass head (one extra pass). A set that is not loaded does nothing (the LUT gives the colour back, no grain, no dust).
// Parameters (see filmlook.speffect): values.x = Look (index), .y = Look Amount %, .z = Grain %, .w = Grain Size, values2.x = Dust %, .y = Weave %, .z = Frame Rate.

float4 Effect(EffectInput e)
{
    int   look      = (int)(e.values.x + 0.5);
    float lookAmt   = saturate(e.values.y / 100.0);
    float grainAmt  = max(e.values.z, 0.0) / 100.0;
    float grainSize = max(e.values.w, 0.25);
    float dustAmt   = max(e.values2.x, 0.0) / 100.0;
    float weaveAmt  = max(e.values2.y, 0.0) / 100.0;
    float fps       = max(e.values2.z, 1.0);

    float frame = floor(e.time * fps);

    // gate weave: slow drift plus a small jump every film frame, in picture heights (so it looks the same at any size)
    float2 w = float2(SpPerlin(float2(e.time * 2.3, 1.7)), SpPerlin(float2(e.time * 2.9, 8.3))) * 0.6
             + (SpHash22(float2(frame, 3.0)) - 0.5) * 0.8;
    float2 off = float2(w.x / e.aspect, w.y) * weaveAmt * 0.004;
    float4 src = Fetch(e.uv + off);
    float3 rgb = src.rgb;

    // the look
    float lutSize = SpLutSize(SPARKY_TEX_LUTS);
    int   nLut    = max((int)SpTexSlices(SPARKY_TEX_LUTS), 1);
    float3 graded = SpLutAt(SPARKY_TEX_LUTS, clamp(look, 0, nLut - 1), saturate(rgb), lutSize);
    rgb = lerp(rgb, graded, lookAmt);

    // grain: one plate per film frame, one grain texel = grainSize pixels of a 1080 picture tall frame, a random offset each frame
    float2 px = SpUvToPixel(e.uv, e.aspect, 1080.0);
    float2 gp = px / (grainSize * 1024.0) + SpHash22(float2(frame, 11.0));
    int    gs = (int)SpMod(frame, max(SpTexSlices(SPARKY_TEX_GRAIN), 1.0));
    float  g  = SpTexWrap(SPARKY_TEX_GRAIN, gp, gs).r - 0.5;          // 0 when no set is loaded (SpTexWrap gives 0.5 gray)
    float  l  = SpLuma(rgb);
    float  gw = lerp(1.0, 0.35, abs(l * 2.0 - 1.0));                  // most grain in the mid tones, less in deep shadows and highlights
    rgb += g * 0.6 * grainAmt * gw;

    // dust and scratches: a different plate, flip and place every film frame
    if (dustAmt > 0.0 && FxTexSize(SPARKY_TEX_DUST).x > 1.5)
    {
        float2 dp = e.uv * float2(e.aspect, 1.0) * 0.55 + SpHash22(float2(frame, 5.0));
        if (SpHash11(frame + 9.0) > 0.5)
            dp.x = -dp.x;
        int   ds = (int)floor(SpHash11(frame + 21.0) * SpTexSlices(SPARKY_TEX_DUST));
        float d  = SpTexWrap(SPARKY_TEX_DUST, dp, ds).r;
        rgb = 1.0 - (1.0 - rgb) * (1.0 - saturate(d) * dustAmt);
    }

    rgb = SpDither8(saturate(rgb), px);
    return float4(rgb, src.a);
}
