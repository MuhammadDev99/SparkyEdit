// Zoom. The arriving clip grows from 60% to its size while it fades in; the leaving one swells to 140%
// (and fades out when nothing takes its place).

float4 Transition(TransitionInput t)
{
    float p = saturate(t.progress);
    float eased = p * p * (3.0 - 2.0 * p); // smoothstep

    float scale = t.incoming > 0.5 ? 0.6 + 0.4 * eased : 1.0 + 0.4 * eased;
    float2 uv = (t.uv - 0.5) / scale + 0.5; // scale about the middle of the picture

    float2 edge = step(0.0, uv) * step(uv, 1.0);
    float inside = edge.x * edge.y;

    float4 c = Fetch(saturate(uv));
    float leaving = t.partner > 0.5 ? lerp(1.0 - p, 1.0, t.cover) : 1.0 - p;
    c.a *= inside * (t.incoming > 0.5 ? p : leaving);
    return c;
}
