// Sway: a slow rolling and drifting, like a boat on the water or a floating camera. Sines of different speeds, so it never repeats exactly.
// Contract: kPSEffectDecl in Native/SceneRenderer/Shaders/LayerShaders.h. e.color = the layer so far, Fetch(uv) = this effect's input picture (the result of the effects before it), e.values = the params below in order.

// sparky:pad     <- marker: the scene builder draws the picture's quad BIGGER (floats 7, 8 = room per side; EffectReach.cs works the room out from this effect's parameters), so the moved picture is never cut at its own edge.
// Room around the picture (e.uv is outside 0..1 there): the picture moves as a whole and the room stays empty, nothing is clamped to the edge. Without room (an adjustment layer, a 3D object) it is the plain clamped fetch as before.
float4 MoveTap(float2 uv, bool room)
{
#ifdef SPARKY_MULTIPASS
    return Fetch(room ? uv : saturate(uv));    // the host returns transparent black outside the input (picture + room)
#else
    float4 s = Fetch(saturate(uv));
    bool   on = uv.x >= 0.0 && uv.x <= 1.0 && uv.y >= 0.0 && uv.y <= 1.0;
    return (room && !on) ? float4(0.0, 0.0, 0.0, 0.0) : s;
#endif
}

float4 Effect(EffectInput e)
{
    bool  room = e.values2.w > 0.0 || e.values3.x > 0.0;      // the quad has been made bigger (floats 7, 8)
    float roll  = radians(e.values.x);
    float drift = e.values.y / 100.0;           // picture heights
    float bob   = e.values.z / 100.0;
    float speed = e.values.w;                   // cycles per second
    bool  hide  = e.values2.x > 0.5;
    if (roll < 0.00001 && drift < 0.00001 && bob < 0.00001)
        return e.color;

    float ph = 6.2831853 * speed * e.time;
    float a  = (sin(ph) + 0.35 * sin(ph * 2.3 + 1.7)) / 1.35 * roll;
    float2 off = float2((sin(ph * 0.7 + 0.4) + 0.4 * sin(ph * 1.9 + 2.2)) / 1.4 * drift,
                        (sin(ph * 1.3 + 1.1) + 0.4 * sin(ph * 2.7 + 0.3)) / 1.4 * bob);

    float rad = 0.5 * sqrt(e.aspect * e.aspect + 1.0);
    float D   = max(drift, bob) + roll * rad;
    float s0  = hide ? max(0.25, 1.0 - D / (0.5 * min(e.aspect, 1.0))) : 1.0;

    float2 A = float2(e.aspect, 1.0);
    float2 p = (e.uv - 0.5) * A;
    float cs = cos(a), sn = sin(a);
    float2 q = float2(p.x * cs - p.y * sn, p.x * sn + p.y * cs) * s0 + off;
    return MoveTap(q / A + 0.5, room);
}
