// Whip Pan: both clips are pushed across the screen fast, with a motion blur that is strongest while they move fastest. Like Slide, but snappier.
// Runs once per pixel for EACH clip of the cut (contract: kPSTransitionHead in Native/SceneRenderer/Shaders/LayerShaders.h).
//   t.incoming = 0  the clip that is leaving     t.incoming = 1  the clip that is arriving (drawn over the leaving one)
// Parameters (see whippan.sptrans): t.values.x = blur strength, .y = direction (0 = right to left, 1 = left to right, 2 = bottom to top, 3 = top to bottom).

float4 Transition(TransitionInput t)
{
    float p = saturate(t.progress);
    float eased = p * p * p * (p * (p * 6.0 - 15.0) + 10.0);     // smootherstep: long ease in and out, fast in the middle
    float speed = 30.0 * p * p * (1.0 - p) * (1.0 - p);          // its derivative: how fast the picture moves right now (0..1.9)

    int dirIndex = (int)floor(t.values.y + 0.5);
    float2 dir = dirIndex == 1 ? float2(-1.0, 0.0) : (dirIndex == 2 ? float2(0.0, 1.0) : (dirIndex == 3 ? float2(0.0, -1.0) : float2(1.0, 0.0)));

    // Like Slide: the arriving clip starts one picture away, the leaving one goes one picture away
    float offset = t.incoming > 0.5 ? 1.0 - eased : -eased;
    float2 uv = t.uv - dir * offset;

    // Blur along the direction of travel
    const int N = 14;
    float width = max(t.values.x, 0.0) * speed * 0.5;
    // Premultiplied sum: the picture's OWN alpha (a PNG cut-out) counts, so transparent pixels stay transparent instead of turning into a black box.
    // Taps outside the picture count as fully transparent.
    float4 sum = float4(0.0, 0.0, 0.0, 0.0);
    for (int i = 0; i < N; i++)
    {
        float k = ((float)i / (float)(N - 1)) - 0.5;
        float2 s = uv + dir * (k * width);
        float m = step(0.0, s.x) * step(s.x, 1.0) * step(0.0, s.y) * step(s.y, 1.0);
        float4 f = Fetch(saturate(s));
        sum += float4(f.rgb * f.a, f.a) * m;
    }

    float a = sum.a / (float)N;
    float3 rgb = sum.a > 0.0001 ? sum.rgb / sum.a : float3(0.0, 0.0, 0.0);
    return float4(rgb, a);
}
