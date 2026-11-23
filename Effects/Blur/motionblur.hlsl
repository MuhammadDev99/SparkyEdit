// Motion Blur: a camera-shutter smear. Direction (default), Follow Motion (along the clip's own movement), Zoom or Spin.
// sparky:motion   <- marker: the scene builder (SceneBuilder / MotionBlurMotion.cs) writes the clip's movement into floats 9..14 of this effect's values every frame
// sparky:object   <- marker: the effect also works on a 3D object (cube, sphere, imported model). The renderer draws the object alone into a transparent canvas sized picture and runs this on it: e.uv is then
//                    0..1 over the whole CANVAS (there is no room to add, the whole canvas is room) and the movement in floats 9..14 is that of the object on screen
// sparky:pad      <- marker: the scene builder draws the picture's quad BIGGER (floats 7, 8 = room per side) and the effect wrapper (EffectLibrary.WithStrength) maps e.uv back to the picture's uv,
//                    so e.uv is outside 0..1 in the room around the picture and the smear can spill out of the picture's rectangle
//
// Contract: kPSEffectDecl in Native/SceneRenderer/Shaders/LayerShaders.h. e.color = the layer so far, Fetch(uv) = this effect's input picture (the result of the effects before it), e.values = the params below in order.
//
// values  : x Mode (0 Direction, 1 Follow Motion, 2 Zoom, 3 Spin)   y Amount   z Angle (degrees)   w Shutter angle (degrees, Follow Motion)
// values2 : xy Centre   z Highlights (0..100 %)
// values3 : yz = the clip's movement, uv units per frame, toward the PREVIOUS frame, at the picture's centre   (written by the host)
//           w  = a00,  values4.x = a01,  values4.y = a10,  values4.z = a11: how that movement changes across the picture (turn, zoom, shear), so V(uv) = t + A * (uv - 0.5)
//           (values4.w is the master strength: the wrapper around this function handles it and the effect's mask)
//
// Always 24 taps, jittered per pixel (interleaved gradient noise), so it costs the same whatever the blur length and shows no ghost copies.
// The smear is never cut by the picture's edge: it spills into the room around the picture (taps past the picture are transparent there), and a pixel INSIDE the picture ignores taps past the
// edge, so the picture's own border is never darkened or faded.
// Follow Motion on a clip that stands still returns the picture untouched.

// Interleaved gradient noise on the pixel grid: a stable, evenly spread 0..1 pattern (much smoother than white noise)
float MbJitter(float2 uv)
{
    float2 px = uv / max(fwidth(uv), float2(0.000001, 0.000001));
    return frac(52.9829189 * frac(dot(px, float2(0.06711056, 0.00583715))));
}

float4 Effect(EffectInput e)
{
    float  j       = MbJitter(e.uv);                  // (derivatives: before anything that can return)
    int    mode    = (int)(e.values.x + 0.5);
    float  amount  = e.values.y;
    float  angle   = radians(e.values.z);
    float  shutter = max(e.values.w, 0.0) / 360.0;    // the part of one frame the shutter stays open
    float2 centre  = e.values2.xy;
    float  glow    = saturate(e.values2.z / 100.0);

    float2 mT = float2(e.values3.y, e.values3.z);
    float4 mA = float4(e.values3.w, e.values4.x, e.values4.y, e.values4.z);

    // Nothing to do (these only read the effect's own values, so every pixel decides the same way)
    if (mode == 1 && (shutter <= 0.0001 || (abs(mT.x) + abs(mT.y) + abs(mA.x) + abs(mA.y) + abs(mA.z) + abs(mA.w)) < 0.000001))
        return e.color;
    if (mode != 1 && amount < 0.001)
        return e.color;

    float2 x0   = e.uv - 0.5;
    float2 span = float2(0.0, 0.0);                   // Direction / Follow Motion: the whole smear as a uv vector
    if (mode == 1)
    {
        float2 v = float2(mT.x + mA.x * x0.x + mA.y * x0.y, mT.y + mA.z * x0.x + mA.w * x0.y);
        span = v * shutter;
    }
    else if (mode == 0)
    {
        span = float2(cos(angle), -sin(angle) * e.aspect) * (amount / 100.0);   // % of the width; the vertical part is scaled so the line has the same angle on screen
    }
    float  zoom = amount / 100.0;                     // Zoom: how much the picture grows over the shutter
    float  spin = radians(amount);                    // Spin: how far it turns over the shutter (degrees)
    float2 A    = float2(e.aspect, 1.0);
    bool   here = e.uv.x >= 0.0 && e.uv.x <= 1.0 && e.uv.y >= 0.0 && e.uv.y <= 1.0;   // this pixel is on the picture (not in the room around it)

    float3 csum = float3(0.0, 0.0, 0.0);              // colour, weighted by alpha (and by brightness when Highlights is up)
    float  cw   = 0.0;
    float  asum = 0.0;
    float  wsum = 0.0;
    [unroll]
    for (int k = 0; k < 24; k++)
    {
        float t = (k + j) / 24.0 - 0.5;               // the shutter's open time, centred on this frame

        float2 q;
        if (mode <= 1)
        {
            q = e.uv + span * t;
        }
        else if (mode == 2)
        {
            q = centre + (e.uv - centre) * (1.0 + zoom * t);
        }
        else
        {
            float  a = spin * t;
            float2 p = (e.uv - centre) * A;
            float2 r = float2(p.x * cos(a) - p.y * sin(a), p.x * sin(a) + p.y * cos(a));
            q = centre + r / A;
        }

        bool   on   = q.x >= 0.0 && q.x <= 1.0 && q.y >= 0.0 && q.y <= 1.0;       // the tap is on the picture
        float4 s    = Fetch(saturate(q));
        float  tw   = (on || !here) ? 1.0 : 0.0;                                    // off the picture: transparent in the room, ignored on the picture
        s.a        *= on ? 1.0 : 0.0;
        float  luma = dot(s.rgb, float3(0.2126, 0.7152, 0.0722));
        float  w    = s.a * (1.0 + glow * 8.0 * smoothstep(0.6, 1.0, luma)) * tw;   // bright pixels leave stronger streaks, like real lights

        csum += s.rgb * w;
        cw   += w;
        asum += s.a * tw;
        wsum += tw;
    }

    if (wsum < 0.5)
        return e.color;
    float3 rgb = cw > 0.00001 ? csum / cw : e.color.rgb;
    return float4(rgb, asum / wsum);
}
