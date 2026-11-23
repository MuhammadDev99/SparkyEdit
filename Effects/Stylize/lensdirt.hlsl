// Lens Dirt (Stage 04, image sets): the plates of the built-in set `lensdirt` (Resources/EffectTextures/lensdirt, 3 gray plates: smudges, specks, a fingerprint; bright where the glass is dirty) are lit by the
// BLURRED HIGHLIGHTS of the picture: 16 taps on a spiral gather the light above the threshold, the dirt multiplies it, the result is screened over the picture. Where the picture is dark the dirt is invisible.
// It calls Fetch (the taps), so it is a pass head: one extra pass. A missing set is a 1x1 array and the effect then changes nothing.
// Parameters (see lensdirt.speffect): values.x = Amount %, .y = Threshold %, .z = Spread (picture heights), .w = Dirt (0 = all three plates, 1..3 = that plate), values2.x = Scale %, values3 = Tint (colour).

float4 Effect(EffectInput e)
{
    // derivative based: at the top, once, before any branch
    float lod = FxTexAutoLod(SPARKY_TEX_LENSDIRT, e.uv);

    float amount = max(e.values.x, 0.0) / 100.0;
    float thr    = clamp(e.values.y / 100.0, 0.05, 0.98);
    float spread = max(e.values.z, 0.005);
    int   dirt   = (int)(e.values.w + 0.5);
    float scale  = max(e.values2.x, 10.0) / 100.0;
    float3 tint  = max(e.values3.rgb, 0.0);

    float4 src = Fetch(e.uv);
    if (amount <= 0.0 || FxTexSize(SPARKY_TEX_LENSDIRT).x < 2.0)
        return src;

    // 1) the light the lens sees: highlights above the threshold, gathered over a wide disc
    float3 glow = float3(0.0, 0.0, 0.0);
    for (int i = 0; i < 16; i++)
    {
        float  r  = sqrt((i + 0.5) / 16.0);
        float  an = i * 2.39996323;
        float2 o  = float2(cos(an), sin(an)) * r * spread;
        o.x /= e.aspect;                                              // spread is measured in picture heights: the disc stays round
        float3 c  = Fetch(e.uv + o).rgb;
        float  w  = saturate((SpLuma(c) - thr) / (1.0 - thr));
        glow += c * (w * w);
    }
    glow *= 1.0 / 16.0;

    // 2) the glass: cover fit of the plate over the picture
    int    count = max((int)SpTexSlices(SPARKY_TEX_LENSDIRT), 1);
    float2 size  = FxTexSize(SPARKY_TEX_LENSDIRT);
    float  pa    = size.x / max(size.y, 1.0);
    float2 fit   = e.aspect > pa ? float2(1.0, pa / e.aspect) : float2(e.aspect / pa, 1.0);
    float2 uv    = (e.uv - 0.5) * fit / scale + 0.5;
    float  d;
    if (dirt > 0)
    {
        d = FxTexLod(SPARKY_TEX_LENSDIRT, uv, clamp(dirt - 1, 0, count - 1), lod).r;
    }
    else
    {
        d = FxTexLod(SPARKY_TEX_LENSDIRT, uv, 0, lod).r;
        for (int k = 1; k < 3; k++)                                   // a constant bound: the set has 3 plates, a smaller set just repeats its last one
            d = max(d, FxTexLod(SPARKY_TEX_LENSDIRT, uv + float2(0.31 * k, 0.17 * k), min(k, count - 1), lod).r);
    }

    // 3) the dirt lit by the light; screen blend (it can only add light)
    float3 lit = saturate(glow * d * amount * 4.0) * tint;
    float3 rgb = SpBlendScreen(src.rgb, lit);
    rgb = SpDither8(rgb, SpUvToPixel(e.uv, e.aspect, 1080.0));
    return float4(saturate(rgb), src.a);
}
