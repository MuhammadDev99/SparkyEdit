// Wipe: a straight edge sweeps over the picture and reveals the arriving clip behind it.
// Runs once per pixel for EACH clip of the cut (contract: kPSTransitionHead in Native/SceneRenderer/Shaders/LayerShaders.h).
//   t.incoming = 0  the clip that is leaving     t.incoming = 1  the clip that is arriving (drawn over the leaving one)
// Geometry is measured on the CANVAS (t.screen), not on the clip's own picture, so two clips of different size or position are cut by the same edge.
// Parameters (see wipe.sptrans): t.values.x = angle in degrees (0 = from the left, 90 = from the top, 180 = from the right, 270 = from the bottom), .y = softness of the edge.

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
    float a = radians(t.values.x);
    float2 dir = float2(cos(a), sin(a));       // y is down: 90 degrees = towards the bottom
    float soft = max(t.values.y, 0.0005);

    // Position of the pixel along the sweep direction, and how far the sweep has to go to cover the whole picture
    float s = dot(t.screen - 0.5, dir);
    float extent = 0.5 * (abs(dir.x) + abs(dir.y));
    float pos = lerp(-extent - soft, extent + soft, p);

    float reveal = 1.0 - smoothstep(pos - soft, pos + soft, s);
    return Composite(t, Fetch(t.uv), reveal);
}
