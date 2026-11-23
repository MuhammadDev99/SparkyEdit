// Barn Doors: the picture opens like a pair of doors from its middle and shows the arriving clip in the gap (or, reversed, the gap closes from the edges).
// Runs once per pixel for EACH clip of the cut (contract: kPSTransitionHead in Native/SceneRenderer/Shaders/LayerShaders.h).
//   t.incoming = 0  the clip that is leaving     t.incoming = 1  the clip that is arriving (drawn over the leaving one)
// Geometry is measured on the CANVAS (t.screen), not on the clip's own picture, so two clips of different size or position are cut by the same edge.
// Parameters (see barndoors.sptrans): t.values.x = softness, .y = 1 opens up / down instead of left / right, .z = 1 closes in from the edges.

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
    float soft = max(t.values.x, 0.0005);

    // 0 in the middle of the picture, 1 at its edge, along the axis the doors open on
    float q = t.values.y > 0.5 ? abs(t.screen.y - 0.5) * 2.0 : abs(t.screen.x - 0.5) * 2.0;
    q = t.values.z > 0.5 ? 1.0 - q : q;

    float pos = p * (1.0 + 2.0 * soft) - soft;
    float reveal = 1.0 - smoothstep(pos - soft, pos + soft, q);
    return Composite(t, Fetch(t.uv), reveal);
}
