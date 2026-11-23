// Ink Mix (PAIR transition): domain-warped fractal ink blooms carry the arriving clip into the leaving one. Where the two meet, their colours bleed into a darker, mixed edge.
// Progress 0 is exactly the leaving clip and progress 1 exactly the arriving clip (the bleed is zero away from the edge). The ink slowly boils with t.time.
// Parameters (see inkmix.sptrans): t.values.x = Scale, .y = Warp, .z = Softness, .w = Bleed, t.values2.x = Boil.
float4 Transition(PairInput t)
{
    float p     = saturate(t.progress);
    float scale = max(t.values.x, 0.2);
    float warp  = clamp(t.values.y, 0.0, 4.0);
    float edge  = clamp(t.values.z, 0.03, 0.6);
    float bleed = saturate(t.values.w);
    float boil  = max(t.values2.x, 0.0);

    float2 q = SpCentered(t.uv, t.aspect) * scale + float2(t.seed * 31.7, t.seed * 17.3);
    float2 w = SpDomainWarp(q, warp, t.time * boil);
    float  n = saturate(SpRemap(SpFbm(w, 5), 0.25, 0.75, 0.0, 1.0));

    float x      = (p * (1.0 + edge) - n) / edge;
    float reveal = SpSmootherstep(0.0, 1.0, x);
    float band   = 4.0 * saturate(x) * (1.0 - saturate(x));

    float4 a = FetchFrom(t.uv);
    float4 b = FetchTo(t.uv);
    float4 o = SpUnpremul(SpPremul(a) * (1.0 - reveal) + SpPremul(b) * reveal);

    float3 mixed = 0.5 * (a.rgb + b.rgb);
    o.rgb = lerp(o.rgb, mixed, bleed * band);        // colour bleeding across the boundary
    o.rgb *= 1.0 - 0.45 * bleed * band;              // the ink pools darker where the shots meet
    return o;
}
