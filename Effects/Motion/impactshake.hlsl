// Impact Shake: a hit every Interval seconds: the picture is slammed in a random direction, rattles and settles (exponential decay), with an optional zoom punch.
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
    float amt      = e.values.x / 100.0;        // picture heights
    float interval = max(0.05, e.values.y);
    float decay    = e.values.z;
    float freq     = e.values.w;
    float rot      = radians(e.values2.x);
    float punch    = e.values2.y / 100.0;
    float blur     = e.values2.z / 100.0;
    float seed     = e.values3.y;                // float 9 (7 and 8 are the room)
    bool  hide     = e.values3.z > 0.5;
    if (amt < 0.00001 && rot < 0.00001 && punch < 0.00001)
        return e.color;

    // the zoom only has to cover the biggest slam (the punch zooms further in, which is always safe)
    float rad = 0.5 * sqrt(e.aspect * e.aspect + 1.0);
    float D   = amt + rot * rad;
    float s0  = hide ? max(0.25, 1.0 - D / (0.5 * min(e.aspect, 1.0))) : 1.0;

    float2 A = float2(e.aspect, 1.0);
    float2 p = (e.uv - 0.5) * A;
    float shutter = blur / 24.0;
    int n = blur > 0.005 ? 8 : 1;

    float4 sum = 0;
    for (int k = 0; k < 8; k++)
    {
        if (k >= n) break;
        float t     = max(0.0, e.time - shutter * (n > 1 ? (float)k / (float)(n - 1) : 0.0));
        float burst = floor(t / interval);
        float tt    = t - burst * interval;                       // seconds since the last hit
        float env   = exp(-decay * tt);
        float ang   = H(burst * 3.1 + seed * 17.0) * 6.2831853;   // the direction of this hit
        float ph    = H(burst * 1.7 + seed * 29.0) * 97.0;        // where in the noise this hit starts
        float x     = tt * freq + ph;
        float osc   = cos(6.2831853 * freq * tt * 0.5);           // the rattle along the hit's direction
        float2 off  = env * (float2(cos(ang), sin(ang)) * osc * 0.7 + float2(N(x, 0.0), N(x, 1.0)) * 0.3) * amt;
        float a     = env * N(x, 2.0) * rot;
        float z     = max(0.1, s0 - punch * env);
        float cs = cos(a), sn = sin(a);
        float2 q = float2(p.x * cs - p.y * sn, p.x * sn + p.y * cs) * z + off;
        float4 s = MoveTap(q / A + 0.5, room);
        sum += float4(s.rgb * s.a, s.a);
    }
    sum /= (float)n;
    return sum.a > 0.0001 ? float4(sum.rgb / sum.a, sum.a) : float4(0, 0, 0, 0);
}
