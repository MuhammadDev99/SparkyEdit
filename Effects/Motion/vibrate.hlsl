// Vibrate: a fast, tight buzz, like a camera on a running engine. Any direction, or only sideways / up and down.
// Contract: kPSEffectDecl in Native/SceneRenderer/Shaders/LayerShaders.h. e.color = the layer so far, Fetch(uv) = this effect's input picture (the result of the effects before it), e.values = the params below in order.

float H(float n)
{
    float p = frac((n + 0.37) * 0.1031);
    p *= p + 33.33;
    p *= p + p;
    return frac(p);
}

float N(float x, float k)
{
    float i = floor(x);
    float f = x - i;
    f = f * f * f * (f * (f * 6.0 - 15.0) + 10.0);
    return lerp(H(i + k * 57.0), H(i + 1.0 + k * 57.0), f) * 2.0 - 1.0;
}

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
    float amt  = e.values.x / 100.0;            // picture heights
    float freq = e.values.y;
    int   dir  = (int)(e.values.z + 0.5);       // 0 any, 1 horizontal, 2 vertical
    float blur = e.values.w / 100.0;
    float seed = e.values2.x * 4.0;
    bool  hide = e.values2.y > 0.5;
    if (amt < 0.00001)
        return e.color;

    float s0 = hide ? max(0.25, 1.0 - amt / (0.5 * min(e.aspect, 1.0))) : 1.0;

    float2 A = float2(e.aspect, 1.0);
    float2 p = (e.uv - 0.5) * A;
    float shutter = blur / 24.0;
    int n = blur > 0.005 ? 6 : 1;

    float4 sum = 0;
    for (int k = 0; k < 6; k++)
    {
        if (k >= n) break;
        float t = e.time - shutter * (n > 1 ? (float)k / (float)(n - 1) : 0.0);
        float x = t * freq;
        // pushed and clamped, so the buzz often reaches its full width instead of hovering around the middle
        float2 off = clamp(float2(N(x, seed), N(x, seed + 1.0)) * 1.6, -1.0, 1.0) * amt;
        if (dir == 1) off.y = 0.0;
        if (dir == 2) off.x = 0.0;
        float4 s = MoveTap((p * s0 + off) / A + 0.5, room);
        sum += float4(s.rgb * s.a, s.a);
    }
    sum /= (float)n;
    return sum.a > 0.0001 ? float4(sum.rgb / sum.a, sum.a) : float4(0, 0, 0, 0);
}
