// Glow: the bright part of the picture (above the threshold) is blurred with a golden-angle spiral and added back. The halo spills out past the picture's own edges.
// sparky:pad     <- marker: the scene builder draws the picture's quad BIGGER (floats 7, 8 = room per side) and the effect wrapper (EffectLibrary.WithStrength) maps e.uv back to the picture's uv,
//                   so e.uv is outside 0..1 in the room around the picture and the halo can spill out of the picture's rectangle (same mechanism as Motion Blur)
// sparky:reach   <- marker: the scene builder (EffectReach.cs) sizes that room from float 1 (Radius, % of the picture's width): the halo reaches that far from a bright pixel
// Contract: kPSEffectDecl in Native/SceneRenderer/Shaders/LayerShaders.h. e.color = the layer so far, Fetch(uv) = this effect's input picture (the result of the effects before it), e.values = the params below in order.
//
// values : x Threshold (%)   y Radius (% of the width)   z Intensity (%)
//
// In the room the picture is transparent, so the halo there is drawn as light with its own alpha (colour = the halo's hue, alpha = its strength); on the picture it is a screen blend as before.
// Taps past the picture's edge add no light (when there is room), so the picture's border does not smear outwards.

float4 Effect(EffectInput e)
{
    float r = e.values.y / 100.0;
    float th = e.values.x / 100.0;
    bool  room = e.values2.w > 0.0 || e.values3.x > 0.0;      // the quad has been made bigger: taps past the picture are "nothing", not the picture's edge colour
    float3 acc = 0;
    float wsum = 0;
    for (int k = 0; k < 28; k++)
    {
        float t = (k + 0.5) / 28.0;
        float ang = k * 2.39996323;
        float2 o = float2(cos(ang), sin(ang)) * sqrt(t) * r;
        o.y *= e.aspect;
        float2 q = e.uv + o;
        bool   on = q.x >= 0.0 && q.x <= 1.0 && q.y >= 0.0 && q.y <= 1.0;
        float4 s = Fetch(saturate(q));
        float l = max(s.r, max(s.g, s.b));
        float bright = saturate((l - th) / max(0.001, 1.0 - th));
        float w = 1.0 - t * 0.6;                              // a little denser in the middle
        float tap = (room && !on) ? 0.0 : s.a;                // a see-through pixel (text between the letters) gives no light
        acc += s.rgb * bright * tap * w;
        wsum += w;
    }
    float3 g = acc / max(wsum, 0.0001) * (e.values.z / 100.0) * 2.0;   // the light the halo adds
    float3 add = saturate(g);
    float  ga = max(add.r, max(add.g, add.b));                         // its strength as an alpha
    float  a = e.color.a;

    float3 screen = 1.0 - (1.0 - e.color.rgb) * (1.0 - add);           // screen blend on the picture
    float3 light = add / max(ga, 0.0001);                              // the halo alone: its hue at full brightness, the strength is its alpha
    float  outA = a + ga * (1.0 - a);
    float3 rgb = (screen * a + light * ga * (1.0 - a)) / max(outA, 0.0001);
    return float4(outA > 0.0001 ? rgb : e.color.rgb, outA);
}
