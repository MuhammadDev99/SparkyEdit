// Pixel Dissolve: the picture is cut into square blocks, each block switches to the arriving clip at its own random moment.
// Runs once per pixel for EACH clip of the cut (contract: kPSTransitionHead in Native/SceneRenderer/Shaders/LayerShaders.h).
//   t.incoming = 0  the clip that is leaving     t.incoming = 1  the clip that is arriving (drawn over the leaving one)
// Both clips use the same pattern (t.seed), so the blocks agree across the cut.
// Geometry is measured on the CANVAS (t.screen), not on the clip's own picture, so two clips of different size or position are cut by the same edge.
// Parameters (see pixeldissolve.sptrans): t.values.x = blocks across the picture, .y = softness (how long a block takes to fade over).

float Hash21(float2 p)
{
    float3 q = frac(float3(p.xyx) * 0.1031);
    q += dot(q, q.yzx + 33.33);
    return frac((q.x + q.y) * q.z);
}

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
    float across = max(2.0, t.values.x);
    float soft = max(t.values.y, 0.001);

    // Square blocks on screen (aspect corrected)
    float2 cell = floor(t.screen * float2(across, across / max(t.screenAspect, 0.01)));
    float moment = Hash21(cell + float2(t.seed * 41.0, 7.0));

    // 0 before the block's moment, 1 once it has passed (soft ramps it over)
    float reveal = smoothstep(0.0, 1.0, saturate((p * (1.0 + soft) - moment) / soft));
    return Composite(t, Fetch(t.uv), reveal);
}
