// Radial Wipe (clock wipe): an edge turns around the centre of the picture like the hand of a clock and reveals the arriving clip.
// Runs once per pixel for EACH clip of the cut (contract: kPSTransitionHead in Native/SceneRenderer/Shaders/LayerShaders.h).
//   t.incoming = 0  the clip that is leaving     t.incoming = 1  the clip that is arriving (drawn over the leaving one)
// Geometry is measured on the CANVAS (t.screen), not on the clip's own picture, so two clips of different size or position are cut by the same edge.
// Parameters (see radialwipe.sptrans): t.values.x = softness, .y = start angle in degrees (0 = from the top), .z = 1 turns counter-clockwise.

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

    // Angle of the pixel around the centre, 0..1 turn, 0 = straight up, clockwise
    float2 d = t.screen - 0.5;
    float turn = atan2(d.x, -d.y) / 6.28318530718;
    turn = frac(turn + 1.0 - t.values.y / 360.0);
    turn = t.values.z > 0.5 ? 1.0 - turn : turn;

    float pos = p * (1.0 + 2.0 * soft) - soft;
    float reveal = 1.0 - smoothstep(pos - soft, pos + soft, turn);
    return Composite(t, Fetch(t.uv), reveal);
}
