// Auto Motion Blur: a camera-shutter smear along the movement the host MEASURES (no angle to set).
// sparky:object   <- marker: the effect also works on a 3D object (cube, sphere, imported model): the renderer draws the object alone into a transparent canvas sized picture and runs this on it
//                    (e.uv = 0..1 over the whole canvas). An object has no footage, so only its own movement (Position / Scale / Rotation keys, tracking, a camera clip) is blurred along.
// sparky:automotion   <- marker: the scene builder (SceneBuilder / AutoMotionBlur.cs) writes the movement into floats 9..14 of this effect's values every frame:
//                        the footage's own movement (ContentMotion.cs: found in the pictures of neighbouring frames) and / or the clip's movement (position / scale / rotation keys,
//                        tracking, a camera clip), already scaled by Amount and limited to Max length
// sparky:pad          <- marker: the scene builder draws the picture's quad BIGGER (floats 7, 8 = room per side) and the effect wrapper (EffectLibrary.WithStrength) maps e.uv back to the picture's uv,
//                        so e.uv is outside 0..1 in the room around the picture and the smear can spill out past the picture's edge (same mechanism as Motion Blur)
//
// Contract: kPSEffectDecl in Native/SceneRenderer/Shaders/LayerShaders.h. e.color = the layer so far, Fetch(uv) = this effect's input picture (the result of the effects before it), e.values = the params in automotionblur.speffect order.
//
// values  : x Motion source   y Amount   z Shutter angle (degrees)   w Smoothing   (the host uses x, y, w and Max length; the shader needs the shutter)
// values2 : x Max length (host)   y Highlights (0..100 %)   zw room around the picture (see sparky:pad)
// values3 : x room (y)   yz = movement, uv units per frame, at the picture's centre   w = a00
// values4 : x a01   y a10   z a11   (w = master strength, handled by the wrapper)      V(uv) = t + A * (uv - 0.5)
//
// Always 24 taps, jittered per pixel (interleaved gradient noise): the cost does not depend on the blur length and there are no ghost copies.
// The smear is never cut by the picture's edge (it spills into the room around the picture, which is transparent) and a pixel INSIDE the picture ignores taps past the edge,
// so the picture's own border is never darkened. When nothing moves the picture is returned untouched.

float AmbJitter(float2 uv)
{
    float2 px = uv / max(fwidth(uv), float2(0.000001, 0.000001));
    return frac(52.9829189 * frac(dot(px, float2(0.06711056, 0.00583715))));
}

float4 Effect(EffectInput e)
{
    float  j       = AmbJitter(e.uv);                 // (derivatives: before anything that can return)
    float  shutter = max(e.values.z, 0.0) / 360.0;    // the part of one frame the shutter stays open
    float  glow    = saturate(e.values2.y / 100.0);

    float2 mT = float2(e.values3.y, e.values3.z);
    float4 mA = float4(e.values3.w, e.values4.x, e.values4.y, e.values4.z);

    // Nothing moves (or no shutter): the picture as it is. These only read the effect's own values, so every pixel decides the same way.
    if (shutter <= 0.0001 || (abs(mT.x) + abs(mT.y) + abs(mA.x) + abs(mA.y) + abs(mA.z) + abs(mA.w)) < 0.000001)
        return e.color;

    float2 x0   = e.uv - 0.5;
    float2 v    = float2(mT.x + mA.x * x0.x + mA.y * x0.y, mT.y + mA.z * x0.x + mA.w * x0.y);
    float2 span = v * shutter;                        // the whole smear of this pixel as a uv vector
    bool   here = e.uv.x >= 0.0 && e.uv.x <= 1.0 && e.uv.y >= 0.0 && e.uv.y <= 1.0;   // this pixel is on the picture (not in the room around it)

    float3 csum = float3(0.0, 0.0, 0.0);              // colour, weighted by alpha (and by brightness when Highlights is up)
    float  cw   = 0.0;
    float  asum = 0.0;
    float  wsum = 0.0;
    [unroll]
    for (int k = 0; k < 24; k++)
    {
        float  t = (k + j) / 24.0 - 0.5;              // the shutter's open time, centred on this frame
        float2 q = e.uv + span * t;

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
