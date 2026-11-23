// Luma Matte (PAIR transition, see docs/pair-transitions.md): the arriving clip appears through the BRIGHTNESS of a clip, like a luma matte in a compositor.
// A pixel is revealed when the sweeping threshold passes its luma, so the picture itself decides the shape of the wipe. The edge can glow (blackbody tint).
// Progress 0 is exactly the leaving clip and progress 1 exactly the arriving clip (the glow fades in and out at the ends).
// Parameters (see lumamatte.sptrans): t.values.x = Direction (0 dark first, 1 bright first), .y = Matte (0 = leaving clip's luma, 1 = arriving clip's), .z = Softness, .w = Glow.
float4 Transition(PairInput t)
{
    float p    = saturate(t.progress);
    float soft = clamp(t.values.z, 0.01, 0.6);
    float glow = max(t.values.w, 0.0);

    float4 a = FetchFrom(t.uv);
    float4 b = FetchTo(t.uv);

    float4 m    = t.values.y > 0.5 ? b : a;
    float  luma = saturate(SpLuma(m.rgb));
    luma        = t.values.x > 0.5 ? 1.0 - luma : luma;

    float x      = (p * (1.0 + soft) - luma) / soft;      // below 0: not reached yet, 0..1: in the soft edge, above 1: revealed
    float reveal = SpSmootherstep(0.0, 1.0, x);

    float4 o = SpUnpremul(SpPremul(a) * (1.0 - reveal) + SpPremul(b) * reveal);

    float band = 4.0 * saturate(x) * (1.0 - saturate(x));
    float life = smoothstep(0.0, 0.06, p) * (1.0 - smoothstep(0.94, 1.0, p));
    float heat = band * life * glow;
    o.rgb += SpBlackbody(2400.0 + 2600.0 * band) * heat;
    o.a    = max(o.a, saturate(heat));
    return o;
}
