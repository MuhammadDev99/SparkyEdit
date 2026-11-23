// Spin: the arriving clip spins in from the middle of the picture, growing as it turns, while it fades over the leaving clip.
// Runs once per pixel for EACH clip of the cut (contract: kPSTransitionHead in Native/SceneRenderer/Shaders/LayerShaders.h).
//   t.incoming = 0  the clip that is leaving     t.incoming = 1  the clip that is arriving (drawn over the leaving one)
// Parameters (see spin.sptrans): t.values.x = rotation in degrees (the turn the arriving clip still has to make at the start), .y = scale it starts at (0..1).
// The leaving clip stays where it is (solid underneath); a clip on its own fades in / out.

float4 Transition(TransitionInput t)
{
    float p = saturate(t.progress);
    float eased = p * p * (3.0 - 2.0 * p);

    if (t.incoming < 0.5)
    {
        float4 c = Fetch(t.uv);
        c.a *= t.partner > 0.5 ? lerp(1.0 - eased, 1.0, t.cover) : 1.0 - eased;
        return c;
    }

    float angle = radians(t.values.x) * (1.0 - eased);
    float scale = lerp(clamp(t.values.y, 0.01, 1.0), 1.0, eased);

    // Rotate / scale around the centre of the picture (aspect corrected, so the turn is a real turn)
    float2 aspect = float2(max(t.aspect, 0.01), 1.0);
    float2 q = (t.uv - 0.5) * aspect;
    float cs = cos(angle);
    float sn = sin(angle);
    q = float2(cs * q.x + sn * q.y, -sn * q.x + cs * q.y) / scale;
    float2 uv = q / aspect + 0.5;

    float inside = step(0.0, uv.x) * step(uv.x, 1.0) * step(0.0, uv.y) * step(uv.y, 1.0);
    float4 c = Fetch(saturate(uv));
    c.a *= inside * smoothstep(0.0, 0.6, p);
    return c;
}
