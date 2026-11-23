// Pixelate: the picture breaks up into bigger and bigger blocks, the clips swap in the middle, and the new picture sharpens up again.
// Runs once per pixel for EACH clip of the cut (contract: kPSTransitionHead in Native/SceneRenderer/Shaders/LayerShaders.h).
//   t.incoming = 0  the clip that is leaving     t.incoming = 1  the clip that is arriving (drawn over the leaving one)
// Geometry is measured on the CANVAS (t.screen), not on the clip's own picture, so two clips of different size or position are cut by the same edge.
// Parameters (see pixelate.sptrans): t.values.x = the number of blocks across the picture at the coarsest moment.

// A clip with a partner (a transition between two clips): the arriving clip is cut out by `reveal` and the leaving clip stays solid underneath.
// A clip on its own (a transition on the start or the end of one clip): it reveals / hides itself against whatever is below it.
float4 Composite(TransitionInput t, float4 c, float reveal)
{
    // The leaving clip stays solid underneath only while the arriving one hides it completely (t.cover = 1). Otherwise (a smaller, moved or see-through
    // picture) it goes away with the same edge, so it does not hang around uncovered until the cut and then vanish.
    float leaving = t.partner > 0.5 ? lerp(1.0 - reveal, 1.0, t.cover) : 1.0 - reveal;
    c.a *= t.incoming > 0.5 ? reveal : leaving;
    return c;
}

float4 Transition(TransitionInput t)
{
    float p = saturate(t.progress);

    // 0 at both ends, 1 in the middle: how coarse the picture is
    float bell = sin(p * 3.14159265);
    bell = bell * bell;

    // Blocks across: from "finer than a pixel" down to the chosen count and back (a log scale, so it feels even)
    float coarse = max(2.0, t.values.x);
    float across = exp2(lerp(log2(2048.0), log2(coarse), bell));
    float2 grid = float2(across, across / max(t.screenAspect, 0.01));
    float2 uv = ScreenToUv(t, (floor(t.screen * grid) + 0.5) / grid);   // blocks of the CANVAS, seen through this clip
    uv = bell < 0.002 ? t.uv : uv;                                // untouched at both ends (no softening on big pictures)

    // The clips swap while the picture is at its coarsest
    float reveal = smoothstep(0.42, 0.58, p);
    return Composite(t, Fetch(saturate(uv)), reveal);
}
