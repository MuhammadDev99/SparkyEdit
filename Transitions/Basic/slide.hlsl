// Slide (push, right to left). The arriving clip travels in from the right edge, the leaving one goes out to the left.
// Offsets are in picture widths, so the clips move together: the arriving one is exactly one width behind the leaving one.

float4 Transition(TransitionInput t)
{
    float p = saturate(t.progress);
    float eased = p * p * (3.0 - 2.0 * p); // smoothstep: starts and ends gently

    float offset = t.incoming > 0.5 ? 1.0 - eased : -eased; // + = to the right
    float2 uv = float2(t.uv.x - offset, t.uv.y);

    // Outside the picture there is nothing to show (the quad is wider than what is left of the clip)
    float inside = step(0.0, uv.x) * step(uv.x, 1.0);

    float4 c = Fetch(saturate(uv));
    c.a *= inside;
    return c;
}
