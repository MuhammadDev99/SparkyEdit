// Handheld: the picture drifts like a camera held in the hands: slow wandering, a fine fast tremor, a little roll and a gentle breathing zoom.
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

float F(float x, float k)
{
    return (N(x, k) + 0.5 * N(x * 2.17 + 11.3, k + 0.5)) * 0.6667;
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
    float amt    = e.values.x / 100.0;          // picture heights
    float speed  = e.values.y;
    float rot    = radians(e.values.z);
    float tremor = saturate(e.values.w / 100.0);
    float breath = e.values2.x / 100.0;
    float blur   = e.values2.y / 100.0;
    float seed   = e.values2.z * 4.0;
    bool  hide   = e.values3.y > 0.5;                // float 9 (7 and 8 are the room)
    if (amt < 0.00001 && rot < 0.00001 && breath < 0.00001)
        return e.color;

    // the largest possible move: drift + tremor, the roll and the breathing zoom
    float rad = 0.5 * sqrt(e.aspect * e.aspect + 1.0);
    float D   = amt * (1.0 + 0.5 * tremor) + rot * rad;
    float s0  = hide ? max(0.25, 1.0 - D / (0.5 * min(e.aspect, 1.0)) - breath) : 1.0;

    float2 A = float2(e.aspect, 1.0);
    float2 p = (e.uv - 0.5) * A;
    float shutter = blur / 24.0;
    int n = blur > 0.005 ? 6 : 1;

    float4 sum = 0;
    for (int k = 0; k < 6; k++)
    {
        if (k >= n) break;
        float t = e.time - shutter * (n > 1 ? (float)k / (float)(n - 1) : 0.0);
        float x = t * 0.9 * speed;                // the slow wander
        float y = t * 7.5 * speed;                // the fine tremor
        float2 off = float2(F(x, seed), F(x, seed + 1.0)) * amt
                   + float2(N(y, seed + 6.0), N(y, seed + 7.0)) * (amt * 0.5 * tremor);
        float a = F(x * 1.3, seed + 2.0) * rot;
        float z = s0 + breath * sin(6.2831853 * 0.22 * speed * t + seed);
        float cs = cos(a), sn = sin(a);
        float2 q = float2(p.x * cs - p.y * sn, p.x * sn + p.y * cs) * z + off;
        float4 s = MoveTap(q / A + 0.5, room);
        sum += float4(s.rgb * s.a, s.a);
    }
    sum /= (float)n;
    return sum.a > 0.0001 ? float4(sum.rgb / sum.a, sum.a) : float4(0, 0, 0, 0);
}
