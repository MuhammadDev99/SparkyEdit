// Cross Dissolve. Runs once per pixel for EACH clip of the cut (contract: kPSTransitionHead in Native/SceneRenderer/Shaders/LayerShaders.h).
//   t.incoming = 0  the clip that is leaving     t.incoming = 1  the clip that is arriving (drawn over the leaving one)
// The arriving clip fades in over the leaving one, which stays solid underneath: that IS the cross fade.
// A clip without a partner (a transition on the start or the end of one clip) fades in / out against whatever is below it.

float4 Transition(TransitionInput t)
{
    float p = saturate(t.progress);
    float4 c = Fetch(t.uv);
    // The leaving clip stays solid only while the arriving one hides it completely (t.cover); a smaller or see-through picture fades it out itself
    float leaving = t.partner > 0.5 ? lerp(1.0 - p, 1.0, t.cover) : 1.0 - p;
    c.a *= t.incoming > 0.5 ? p : leaving;
    return c;
}
