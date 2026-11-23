// Organic Dissolve: the arriving clip eats the leaving one through fractal noise (SparkyStd: SpCentered, SpFbm, SpRemap, SpSmootherstep, SpPulse, SpBlackbody), and the front of the eating BURNS:
// a glowing edge in the colour of hot matter (ember red, orange, then yellow-white at the core) with the leaving clip charring just before it.
// Runs once per pixel for EACH clip of the cut (contract: kPSTransitionHead in Native/SceneRenderer/Shaders/LayerShaders.h).
//   t.incoming = 0  the clip that is leaving     t.incoming = 1  the clip that is arriving (drawn over the leaving one)
// Both clips use the same noise (t.seed) measured on the CANVAS (t.screen), so clips of different size or position are cut by the same edge.
// Progress 0 is exactly the leaving clip and progress 1 exactly the arriving clip (the glow is faded in and out at the ends).
// Parameters (see organicdissolve.sptrans): t.values.x = Scale, .y = Edge Width, .z = Glow (0 = a plain noise dissolve), .w = Detail (noise octaves).

float4 Transition(TransitionInput t)
{
    float p     = saturate(t.progress);
    float scale = max(t.values.x, 0.2);
    float edge  = clamp(t.values.y, 0.02, 0.5);
    float glow  = max(t.values.z, 0.0);
    int   oct   = (int)clamp(t.values.w, 1.0, 8.0);

    float2 q = SpCentered(t.screen, t.screenAspect) * scale + float2(t.seed * 31.7, t.seed * 17.3);
    float  n = saturate(SpRemap(SpFbm(q, oct), 0.2, 0.8, 0.0, 1.0));   // 0..1, every pixel's own moment

    float x      = (p * (1.0 + edge) - n) / edge;      // below 0: the front has not reached it, 0..1: inside the burning front, above 1: gone
    float reveal = SpSmootherstep(0.0, 1.0, x);

    float life = smoothstep(0.0, 0.08, p) * (1.0 - smoothstep(0.92, 1.0, p));   // no glow at the very start and end: progress 0 / 1 are the plain clips
    float heat = SpPulse(0.15, 0.85, x) * life;                                // 1 in the burning band, 0 outside it
    float3 burn = SpBlackbody(lerp(1100.0, 3800.0, SpPulse(0.1, 0.5, x))) * glow * heat;
    burn = 1.0 - exp(-burn);                                                   // soft clip: bright, never harsh

    float4 c = Fetch(t.uv);
    if (t.incoming > 0.5)
    {
        c.rgb = lerp(burn, c.rgb, reveal);                                     // the front glows, behind it the clip is itself
        c.a  *= max(reveal, heat * saturate(glow));                            // the glow is also painted ahead of the front, over the leaving clip
        return c;
    }

    c.rgb *= 1.0 - 0.7 * smoothstep(-0.9, 0.1, x) * saturate(glow) * life;     // the leaving clip chars before it is eaten
    float leaving = t.partner > 0.5 ? lerp(1.0 - reveal, 1.0, t.cover) : 1.0 - reveal;
    c.a *= leaving;
    return c;
}
