// sparky:cuts    <- marker: this effect turns parts of the picture transparent; on a 3D object its depth must not stay in the scene where the picture was cut away (see isoOwnDepthWanted in Native/SceneRenderer/Frame/RenderCanvas.cpp)
// sparky:frame   <- marker: on a 3D object / 3D particles this effect sees the object's on-screen bounding rectangle as its picture (uv 0..1), not the whole canvas
// Round Corners: the picture's outline becomes a rounded rectangle; what lies outside it turns transparent. An optional border is drawn inside the new edge.
// Contract: kPSEffectDecl in Native/SceneRenderer/Shaders/LayerShaders.h. e.color = the layer so far, Fetch(uv) = this effect's input picture (the result of the effects before it), e.values = the params below in order.
//
// values = border colour (linear RGBA, alpha = opacity); values2: x Radius (% of half the SHORTER side: 100 = pill / circle), y Feather (% of the picture height), z Border (% of the picture height).
// Everything is measured in picture heights (x scaled by the aspect), so the corners stay circular on any frame.
//
// On a 3D object (the scene builder sets float 7 = values2.w to 1 there) the rectangle of the frame is NOT what gets rounded: the picture holds the object, and a cube seen at an angle is a hexagon whose
// corners lie nowhere near the rectangle's. So the object's own OUTLINE is rounded: its coverage (alpha) is averaged over a disc, and the outline is where that average is one half. A straight edge stays
// where it is (half the disc is inside), every convex corner is cut to a round one, whatever way the object is turned. The disc is sized so the corner comes out with the radius asked for.

float4 Effect(EffectInput e)
{
    float2 hs = float2(e.aspect, 1.0) * 0.5;                       // half size of the picture
    float2 p = (e.uv - 0.5) * float2(e.aspect, 1.0);
    float r = saturate(e.values2.x / 100.0) * min(hs.x, hs.y);     // corner radius

    if (e.values2.w > 0.5)
    {
        // the object's outline (see above)
        float Rb = 0.857 * r;                                      // a disc of this radius cuts a right angle to a corner of radius 1.1666 * Rb
        if (Rb < 0.0004)
            return e.color;
        float2 A = float2(e.aspect, 1.0);

        // Quick answer far from the outline: a ring of taps that is all empty / all full means the disc is too
        float ringSum = 0.0, ringMin = 1.0;
        for (int q0 = 0; q0 < 8; q0++)
        {
            float ang = (float)q0 * 0.7853982;
            float2 o1 = float2(cos(ang), sin(ang)) * Rb, o2 = o1 * 0.5;
            float2 u1 = e.uv + o1 / A, u2 = e.uv + o2 / A;
            float a1 = (u1.x >= 0.0 && u1.x <= 1.0 && u1.y >= 0.0 && u1.y <= 1.0) ? Fetch(u1).a : 0.0;
            float a2 = (u2.x >= 0.0 && u2.x <= 1.0 && u2.y >= 0.0 && u2.y <= 1.0) ? Fetch(u2).a : 0.0;
            ringSum += a1 + a2;
            ringMin = min(ringMin, min(a1, a2));
        }
        if (ringSum < 0.002 && e.color.a < 0.002)
            return float4(e.color.rgb, 0.0);
        if (ringMin > 0.998 && e.color.a > 0.998)
            return e.color;

        // The disc average: a golden-angle spread turned by a different amount at every pixel, so the 80 taps leave fine noise (gone when the picture is put back at its own size) instead of rings of steps
        const int N = 80;
        float jit = frac(sin(dot(e.uv, float2(12.9898, 78.233))) * 43758.5453) * 6.2831853;
        float cov = 0.0;
        for (int i = 0; i < N; i++)
        {
            float a = (float)i * 2.3999632 + jit;
            float2 o = float2(cos(a), sin(a)) * (sqrt(((float)i + 0.5) / (float)N) * Rb);
            float2 u = e.uv + o / A;
            cov += (u.x >= 0.0 && u.x <= 1.0 && u.y >= 0.0 && u.y <= 1.0) ? Fetch(u).a : 0.0;   // outside the picture there is nothing
        }
        cov /= (float)N;
        float dIn = (cov - 0.5) * (1.5707963 * Rb);                // about the distance to the outline, > 0 inside it (exact for a straight edge)

        // One pixel of the CANVAS, in this picture's heights (float 8, from the scene builder): the edge is exactly one canvas pixel soft once the picture is put back, never harder
        float pix = e.values3.x > 0.0 ? e.values3.x : max(fwidth(e.uv.y) * 6.0, 0.00001);
        float wo = max(e.values2.y / 100.0, pix);
        float mo = saturate(0.5 + dIn / wo);                       // the new outline; the object's own anti-aliased edge is kept by taking the smaller of the two, so straight edges do not thin

        float3 rgbO = e.color.rgb;
        float bwO = min(e.values2.z / 100.0, 0.7 * Rb);            // the distance estimate only reaches ~0.78 Rb inside
        if (bwO > 0.0)
        {
            float band = smoothstep(-bwO - pix, -bwO + pix, -dIn);
            rgbO = lerp(rgbO, e.values.rgb, band * saturate(e.values.a));
        }
        return float4(rgbO, min(e.color.a, mo));
    }
    float2 q = abs(p) - hs + r;
    float d = length(max(q, 0.0)) + min(max(q.x, q.y), 0.0) - r;   // < 0 inside the rounded rectangle, 0 on its edge

    float aa = max(fwidth(d), 0.00001);                            // one pixel: the edge is never harder than this
    float w = max(e.values2.y / 100.0, aa);
    float m = 1.0 - smoothstep(-0.5 * w, 0.5 * w, d);

    float3 rgb = e.color.rgb;
    float bw = e.values2.z / 100.0;
    if (bw > 0.0)
    {
        // the band between the edge (d = 0) and bw inside it
        float band = smoothstep(-bw - aa, -bw + aa, d);
        rgb = lerp(rgb, e.values.rgb, band * saturate(e.values.a));
    }
    return float4(rgb, e.color.a * m);
}
