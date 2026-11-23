// Dip to Black. The leaving clip fades to black, stays black for a moment (Hold), then the arriving clip fades up out of black.
// Runs once per pixel for EACH clip of the cut (contract: kPSTransitionHead in Native/SceneRenderer/Shaders/LayerShaders.h).
//   t.incoming = 0  the clip that is leaving     t.incoming = 1  the clip that is arriving (drawn over the leaving one)
// Parameters (see diptoblack.sptrans): t.values.x = hold, the part of the transition that stays fully black (0..0.8).
// A clip on its own (a transition on the start or the end of one clip) simply fades in from / out to black.

float4 Transition(TransitionInput t)
{
    float p = saturate(t.progress);
    float3 dip = float3(0.0, 0.0, 0.0);
    float4 c = Fetch(t.uv);

    // Alone: fade from / to the colour
    if (t.partner < 0.5)
    {
        float k = t.incoming > 0.5 ? p : 1.0 - p;
        c.rgb = lerp(dip, c.rgb, smoothstep(0.0, 1.0, k));
        return c;
    }

    float hold = clamp(t.values.x, 0.0, 0.8);
    float fadeEnd = 0.5 - hold * 0.5;

    if (t.incoming > 0.5)
    {
        // Takes over (hard, the picture is all black then) once the middle is reached, and brightens up out of black
        c.rgb = lerp(dip, c.rgb, smoothstep(0.5 + hold * 0.5, 1.0, p));
        c.a *= step(0.5, p);
    }
    else
    {
        // Stays solid underneath and darkens towards black
        c.rgb = lerp(c.rgb, dip, smoothstep(0.0, max(fadeEnd, 0.001), p));
    }
    return c;
}
