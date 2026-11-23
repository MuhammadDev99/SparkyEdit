// Paper: a literal frame of a video of crumpled paper laid over the picture with a blend mode (default Linear Burn: picture + frame - 1), exactly as if that video sat on top of the picture with that Blend Mode.
// The frames are the video's own colour pixels (Resources\EffectTextures\paper\, made by tools/make_paper_frames.py: nothing is filtered, graded or normalised), loaded ONCE into a GPU texture array
// (the "textures" of paper.speffect; SPARKY_TEX_PAPER below). The effect never calls Fetch, so it fuses into the pass in front of it.
//
// values.x = Seed: which frame is shown (and, with Boil, where the order of frames starts).
// values.z = Blend Mode: the index of the entry in the dropdown = BlendModes.Names (the same list and the same math as the Opacity effect's Blend Mode, copied from Native/SceneRenderer/Shaders/BlendShaders.h).
// values.y = Boil (fps): how often the frame is swapped for another one (0 = one frame, it never moves). The order visits every frame once before any is repeated, a new order every round, never the same frame twice in a row.
//
// The frame covers the picture (cover fit, its own aspect, centred). If the images could not be loaded (the host logs why) the set is the empty 1x1 one and the picture is left as it is.

// ---- the blend functions of BlendShaders.h (everything between BEGIN / END BLEND FUNCTIONS there; keep in step) ----
float SparkyLum(float3 c) { return dot(c, float3(0.3, 0.59, 0.11)); }

float3 SparkyClipColor(float3 c)
{
    float l = SparkyLum(c);
    float n = min(min(c.r, c.g), c.b);
    float x = max(max(c.r, c.g), c.b);
    if (n < 0.0) c = l + (c - l) * l / (l - n);
    if (x > 1.0) c = l + (c - l) * (1.0 - l) / (x - l);
    return c;
}

float3 SparkySetLum(float3 c, float l) { return SparkyClipColor(c + (l - SparkyLum(c))); }

float SparkySat(float3 c) { return max(max(c.r, c.g), c.b) - min(min(c.r, c.g), c.b); }

float3 SparkySetSat(float3 c, float s)
{
    float mn = min(min(c.r, c.g), c.b);
    float mx = max(max(c.r, c.g), c.b);
    if (mx > mn)
        return (c - mn) * s / (mx - mn);
    return float3(0.0, 0.0, 0.0);
}

float SparkyBurn(float b, float s)
{
    if (b >= 1.0) return 1.0;
    if (s <= 0.0) return 0.0;
    return 1.0 - min(1.0, (1.0 - b) / s);
}

float SparkyDodge(float b, float s)
{
    if (b <= 0.0) return 0.0;
    if (s >= 1.0) return 1.0;
    return min(1.0, b / (1.0 - s));
}

float SparkyHardLight(float b, float s)
{
    return s <= 0.5 ? 2.0 * b * s : 1.0 - 2.0 * (1.0 - b) * (1.0 - s);
}

float SparkySoftLight(float b, float s)
{
    if (s <= 0.5)
        return b - (1.0 - 2.0 * s) * b * (1.0 - b);
    float d = b <= 0.25 ? ((16.0 * b - 12.0) * b + 4.0) * b : sqrt(b);
    return b + (2.0 * s - 1.0) * (d - b);
}

// The separable modes, one channel. b = backdrop, s = source.
float SparkyChannel(int mode, float b, float s)
{
    if (mode == 1)  return min(b, s);                                   // Darken
    if (mode == 2)  return b * s;                                       // Multiply
    if (mode == 3)  return SparkyBurn(b, s);                            // Color Burn
    if (mode == 4)  return max(b + s - 1.0, 0.0);                       // Linear Burn
    if (mode == 5)  return max(b, s);                                   // Lighten
    if (mode == 6)  return b + s - b * s;                               // Screen
    if (mode == 7)  return SparkyDodge(b, s);                           // Color Dodge
    if (mode == 8)  return min(b + s, 1.0);                             // Add
    if (mode == 9)  return SparkyHardLight(s, b);                       // Overlay (Hard Light with the layers swapped)
    if (mode == 10) return SparkySoftLight(b, s);                       // Soft Light
    if (mode == 11) return SparkyHardLight(b, s);                       // Hard Light
    if (mode == 12) return clamp(b + 2.0 * s - 1.0, 0.0, 1.0);          // Linear Light
    if (mode == 13) return s <= 0.5 ? SparkyBurn(b, 2.0 * s) : SparkyDodge(b, 2.0 * s - 1.0); // Vivid Light
    if (mode == 14) return s <= 0.5 ? min(b, 2.0 * s) : max(b, 2.0 * s - 1.0);                // Pin Light
    if (mode == 15) return abs(b - s);                                  // Difference
    if (mode == 16) return b + s - 2.0 * b * s;                         // Exclusion
    if (mode == 17) return max(b - s, 0.0);                             // Subtract
    if (mode == 18) return s <= 0.0 ? 1.0 : min(1.0, b / s);           // Divide
    return s;                                                           // Normal
}

// B(backdrop, source): the blended colour before it is mixed in by the source's alpha. Modes 19..22 are the non separable ones (hue / saturation / colour / luminosity).
float3 SparkyBlend(int mode, float3 b, float3 s)
{
    if (mode == 19) return SparkySetLum(SparkySetSat(s, SparkySat(b)), SparkyLum(b)); // Hue
    if (mode == 20) return SparkySetLum(SparkySetSat(b, SparkySat(s)), SparkyLum(b)); // Saturation
    if (mode == 21) return SparkySetLum(s, SparkyLum(b));                              // Color
    if (mode == 22) return SparkySetLum(b, SparkyLum(s));                              // Luminosity
    return float3(SparkyChannel(mode, b.r, s.r), SparkyChannel(mode, b.g, s.g), SparkyChannel(mode, b.b, s.b));
}
// ---- end of the blend functions ----

static const int kPpPrimes[8] = { 5, 7, 11, 13, 17, 19, 23, 29 };

float PpHash(float2 p)
{
    float3 p3 = frac(float3(p.xyx) * 0.1031);
    p3 += dot(p3, p3.yzx + 33.33);
    return frac((p3.x + p3.y) * p3.z);
}

// The frame shown at swap number k of n frames: every round of n swaps visits each frame exactly once, in a different order every round (a prime stride that does not divide n, a random start).
int PpSliceAt(int k, int n, int seed)
{
    if (n <= 1)
        return 0;
    int cycle = k / n;
    int j     = k - cycle * n;
    int pick  = ((int)floor(PpHash(float2((float)cycle + (float)seed * 0.37, 41.0)) * 8.0)) & 7;
    int stride = 1;
    [unroll]
    for (int t = 0; t < 8; t++)
    {
        int pr = kPpPrimes[(pick + t) & 7];
        if (stride == 1 && (n % pr) != 0)
            stride = pr;
    }
    int start = (int)floor(PpHash(float2((float)cycle, 7.0 + (float)seed)) * (float)n);
    return (start + j * stride) % n;
}

float4 Effect(EffectInput e)
{
    int   seed = (int)floor(e.values.x + 0.5);
    float boil = e.values.y;
    int   mode = clamp((int)floor(e.values.z + 0.5), 0, 22);

    float2 size   = FxTexSize(SPARKY_TEX_PAPER);
    int    layers = FxTexLayers(SPARKY_TEX_PAPER);

    // the frame covers the picture, centred, in its own aspect
    float  frameAspect = size.x / max(size.y, 1.0);
    float2 u = e.uv - 0.5;
    if (e.aspect < frameAspect)
        u.x *= e.aspect / frameAspect;
    else
        u.y *= frameAspect / max(e.aspect, 1.0e-4);
    u += 0.5;
    float lod = FxTexAutoLod(SPARKY_TEX_PAPER, u);                     // derivatives: here, before any branch

    if (size.x < 1.5)                                                  // 1x1 = no images were loaded
        return e.color;

    int swap = boil > 0.0 ? ((int)floor(e.time * boil)) % 100000 : 0;
    int slice;
    if (boil > 0.0)
    {
        slice = PpSliceAt(swap, layers, seed);
        if (swap > 0 && slice == PpSliceAt(swap - 1, layers, seed))
            slice = (slice + 1) % layers;                              // never the same frame twice in a row (a round boundary)
    }
    else
    {
        slice = ((seed % layers) + layers) % layers;
    }

    float3 paper = FxTexLod(SPARKY_TEX_PAPER, u, slice, lod).rgb;
    float3 rgb   = saturate(SparkyBlend(mode, saturate(e.color.rgb), paper)); // the picture (straight alpha) blended with the frame; mode 4 = Linear Burn = max(picture + frame - 1, 0)
    return float4(rgb, e.color.a);
}
