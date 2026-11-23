// Iris: a circle grows from a point of the picture and reveals the arriving clip inside it (or, reversed, closes in on that point).
// Runs once per pixel for EACH clip of the cut (contract: kPSTransitionHead in Native/SceneRenderer/Shaders/LayerShaders.h).
//   t.incoming = 0  the clip that is leaving     t.incoming = 1  the clip that is arriving (drawn over the leaving one)
// Geometry is measured on the CANVAS (t.screen), not on the clip's own picture, so two clips of different size or position are cut by the same edge.
// Parameters (see iris.sptrans): t.values.x = softness, .y / .z = centre x / y (0..1), .w = 1 closes the arriving clip in from the outside instead.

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
    float2 centre = float2(t.values.y, t.values.z);
    float2 scale = float2(max(t.screenAspect, 0.01), 1.0);       // circles stay round on screen

    float d = length((t.screen - centre) * scale);

    // The distance to the farthest corner: the circle has covered everything once it reached it
    float2 farX = float2(max(centre.x, 1.0 - centre.x), max(centre.y, 1.0 - centre.y));
    float maxD = length(farX * scale);

    d = t.values.w > 0.5 ? maxD - d : d;
    float pos = p * (maxD + 2.0 * soft) - soft;
    float reveal = 1.0 - smoothstep(pos - soft, pos + soft, d);
    return Composite(t, Fetch(t.uv), reveal);
}
