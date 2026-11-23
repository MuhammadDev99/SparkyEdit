// SparkyStdTex.hlsl: the texture helpers of the Sparky standard shader library (Stage 04). THE SOURCE OF TRUTH for SparkyStdTex.gen.h (tools/gen_sparky_std.py makes it).
// Added to an effect or transition shader ONLY when its source uses an image set (the text SPARKY_TEX_ appears: the host defines that macro for every entry of "textures"), after SparkyStd and the image set
// helpers (FxTexLod ...), before the user's code. A shader without textures does not get it.
// Unlike SparkyStd these functions TAKE a texture array (the macro SPARKY_TEX_<NAME>). That is allowed: rule 1 of Stage 01 forbids reading the layer's own picture, and the pass planner only looks for Fetch( in the effect's source.
// A set that is not loaded is 1 x 1: every helper then returns a neutral value (a LUT gives the colour back, blue noise falls back to SpIgn, wrapped noise gives 0.5 gray).

// ---- Textures (image sets)

// @api float SpLutSize(Texture2DArray t) - the grid size N of a LUT set (the strip is N*N wide and N high); 0 when no LUT is loaded
float SpLutSize(Texture2DArray t)
{
    float2 s = FxTexSize(t);
    return (s.y >= 2.0 && abs(s.x - s.y * s.y) < 0.5) ? s.y : 0.0;
}

// @api float3 SpLutAt(Texture2DArray t, int slice, float3 rgb, float size) - colour grade rgb (0..1, display values) through LUT number `slice` of the set; trilinear (two bilinear taps blended on blue). size = SpLutSize(t)
float3 SpLutAt(Texture2DArray t, int slice, float3 rgb, float size)
{
    if (size < 2.0)
        return rgb;
    float  n  = size;
    float3 c  = saturate(rgb) * (n - 1.0);
    float  b0 = floor(c.b);
    float  b1 = min(b0 + 1.0, n - 1.0);
    float  fb = c.b - b0;
    float2 inner = c.rg + 0.5;
    float2 grid  = float2(n * n, n);
    float3 s0 = FxTexLod(t, float2((b0 * n + inner.x) / grid.x, inner.y / grid.y), slice, 0.0).rgb;
    float3 s1 = FxTexLod(t, float2((b1 * n + inner.x) / grid.x, inner.y / grid.y), slice, 0.0).rgb;
    return lerp(s0, s1, fb);
}

// @api float3 SpLut(Texture2DArray t, float3 rgb, float size) - SpLutAt with slice 0 (a set that holds one look)
float3 SpLut(Texture2DArray t, float3 rgb, float size)
{
    return SpLutAt(t, 0, rgb, size);
}

// @api float SpBlueNoise(Texture2DArray t, float2 pixel, int frame) - blue noise 0..1 at a pixel (tiles over the set's size), slice = frame; dither or jitter samples without clumps. Falls back to SpIgn when no set is loaded
float SpBlueNoise(Texture2DArray t, float2 pixel, int frame)
{
    uint w, h, n;
    t.GetDimensions(w, h, n);
    if (w < 2u)
        return SpIgn(pixel);
    int2 p  = int2(floor(pixel));
    int  iw = (int)w;
    int  ih = (int)h;
    int  nn = (int)n;
    p = int2(((p.x % iw) + iw) % iw, ((p.y % ih) + ih) % ih);
    return t.Load(int4(p, ((frame % nn) + nn) % nn, 0)).r;
}

// @api float4 SpTexWrap(Texture2DArray t, float2 uv, int slice) - bilinear sample that WRAPS (tileable noise, grain): no seam where the image repeats. Mip level 0. 0.5 gray when no set is loaded
float4 SpTexWrap(Texture2DArray t, float2 uv, int slice)
{
    uint w, h, n;
    t.GetDimensions(w, h, n);
    if (w < 2u)
        return float4(0.5, 0.5, 0.5, 1.0);
    float2 p  = uv * float2((float)w, (float)h) - 0.5;
    float2 f  = frac(p);
    int2   i0 = int2(floor(p));
    int    iw = (int)w;
    int    ih = (int)h;
    int    s  = clamp(slice, 0, (int)n - 1);
    int2   a  = int2(((i0.x % iw) + iw) % iw, ((i0.y % ih) + ih) % ih);
    int2   b  = int2((a.x + 1) % iw, (a.y + 1) % ih);
    float4 v00 = t.Load(int4(a.x, a.y, s, 0));
    float4 v10 = t.Load(int4(b.x, a.y, s, 0));
    float4 v01 = t.Load(int4(a.x, b.y, s, 0));
    float4 v11 = t.Load(int4(b.x, b.y, s, 0));
    return lerp(lerp(v00, v10, f.x), lerp(v01, v11, f.x), f.y);
}

// @api float SpTexSlices(Texture2DArray t) - how many images the set holds (1 when none is loaded)
float SpTexSlices(Texture2DArray t)
{
    return (float)FxTexLayers(t);
}
