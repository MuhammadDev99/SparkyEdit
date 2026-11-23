// Film Burn (PAIR transition, image set `burns`): a burn plate of the built-in set (Resources/EffectTextures/burns, 4 plates, 16 bit: R = the time a spot burns 0..1, G = fine detail, B = char) is the map of a fire.
// x = how far the fire is past a pixel = progress * (1 + Edge) - burn time:  x < 0 untouched, 0 .. Edge the burning rim (A chars, then glows blackbody), x > Edge/2 .. Edge the hole opens and B shows.
// Progress 0 is exactly the leaving clip and progress 1 exactly the arriving clip: at 0 every x is <= 0 (hole 0) and at 1 every x is >= Edge (hole 1); char and glow are also multiplied by an envelope that is 0 at both ends.
// Parameters (see filmburn.sptrans): t.values.x = Edge, .y = Heat (kelvin), .z = Glow, .w = Char, t.values2.x = Plate (0 = by the seed of the transition, 1..4 = hold that plate).
float4 Transition(PairInput t)
{
    float p    = saturate(t.progress);
    float edge = clamp(t.values.x, 0.05, 0.5);
    float heat = clamp(t.values.y, 1000.0, 4000.0);
    float glow = max(t.values.z, 0.0);
    float charAmt = saturate(t.values.w);
    int   hold = (int)(t.values2.x + 0.5);

    float4 a = FetchFrom(t.uv);
    float4 b = FetchTo(t.uv);

    // the plate: cover fit of the canvas, one per transition by the seed unless held
    int   count = max((int)SpTexSlices(SPARKY_TEX_BURNS), 1);
    int   slice = hold > 0 ? clamp(hold - 1, 0, count - 1) : min((int)floor(t.seed * count), count - 1);
    float2 size = FxTexSize(SPARKY_TEX_BURNS);
    float  pa   = size.x / max(size.y, 1.0);
    float2 fit  = t.aspect > pa ? float2(1.0, pa / t.aspect) : float2(t.aspect / pa, 1.0);
    float2 uv   = (t.uv - 0.5) * fit + 0.5;
    float4 plate = FxTexLod(SPARKY_TEX_BURNS, uv, slice, 0.0);

    // a set that is not loaded is a 1x1 array of zeros: fall back to a soft noise map so the transition still burns through
    bool  loaded = size.x > 1.5;
    float burnTime = loaded ? plate.r : SpFbm(uv * 3.0, 4);
    float detail   = loaded ? plate.g : SpFbm(uv * 17.0, 3);
    float charMap  = loaded ? plate.b : burnTime;
    burnTime = clamp(burnTime + (SpFbm(uv * 14.0 + t.seed * 9.0, 3) - 0.5) * 0.08, 0.0, 1.0);   // breaks up the soft contours of the plate

    float x    = p * (1.0 + edge) - burnTime;
    float hole = SpSmootherstep(0.5 * edge, edge, x);                          // 0 .. 1 across the second half of the rim
    float rim  = SpPulse(0.5 * edge, 0.5 * edge, x) * (0.6 + 0.8 * detail);    // 0 outside the rim, 1 in the middle of it, flickering with the fine detail
    float env  = SpSmootherstep(0.0, 0.08, p) * (1.0 - SpSmootherstep(0.92, 1.0, p));

    // the leaving shot chars before it burns away: darker and browner towards the rim
    float charMask = SpSmootherstep(-0.35 * edge, 0.35 * edge, x) * charAmt * env * (0.5 + 0.5 * charMap);
    float4 aa = a;
    aa.rgb = a.rgb * (1.0 - 0.85 * charMask) * lerp(float3(1.0, 1.0, 1.0), float3(1.0, 0.75, 0.55), charMask);

    float4 o = SpUnpremul(SpPremul(aa) * (1.0 - hole) + SpPremul(b) * hole);

    // the fire: blackbody colour, hotter in the middle of the rim, exposed onto the picture (never clipped flat)
    float3 fire = SpBlackbody(lerp(heat * 0.6, heat * 1.6, saturate(rim))) * rim * glow * env;
    o.rgb = 1.0 - (1.0 - saturate(o.rgb)) * exp(-fire);
    o.a   = max(o.a, saturate(max(fire.r, max(fire.g, fire.b))));
    return o;
}
