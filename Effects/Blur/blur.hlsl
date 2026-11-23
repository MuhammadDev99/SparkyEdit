// Blur: spiral sampling of its input picture.
// sparky:pad     <- marker: the scene builder draws the picture's quad BIGGER (floats 7, 8 = room per side; EffectReach.cs s_extents works the room out from this effect's parameters),
//                   so e.uv is outside 0..1 in the room around the picture and the effect is NOT confined to the picture's rectangle. Float 7 and 8 are taken, later parameters start at float 9.
// Repeat Edges ON: the picture keeps its own edge (nothing spills). OFF: the blur fades out past the picture's edge into the room.
// Contract: kPSEffectDecl in Native/SceneRenderer/Shaders/LayerShaders.h. e.color = the layer so far, Fetch(uv) = this effect's input picture (the result of the effects before it), e.values = the params below in order.

// 24 taps on a golden-angle spiral: cheap and without visible banding at these radii.
float4 Effect(EffectInput e)
{
    float r = e.values.x / 100.0;
    if (r < 0.0001)
        return e.color;

    bool room = e.values2.w > 0.0 || e.values3.x > 0.0;          // the quad has been made bigger (sparky:pad)
    bool clampEdge = e.values.y > 0.5;
    bool self = e.uv.x >= 0.0 && e.uv.x <= 1.0 && e.uv.y >= 0.0 && e.uv.y <= 1.0;
    if (room && clampEdge && !self)
        return e.color;                                          // Repeat Edges: nothing spills out of the picture (another effect made the room)
    bool spill = room && !clampEdge;                             // taps past the picture count as transparent, so the blur fades out into the room
    float4 sum = 0;
    float weight = 0;
    for (int k = 0; k < 24; k++)
    {
        float t = (k + 0.5) / 24.0;
        float ang = k * 2.39996323;
        float2 o = float2(cos(ang), sin(ang)) * sqrt(t) * r;
        o.y *= e.aspect;
        float2 uv = e.uv + o;
        float inside = (uv.x >= 0.0 && uv.x <= 1.0 && uv.y >= 0.0 && uv.y <= 1.0) ? 1.0 : 0.0;
        float w = (clampEdge || spill) ? 1.0 : inside;
        float use = spill ? inside : w;
        float4 s = Fetch(saturate(uv));
        sum += float4(s.rgb * s.a, s.a) * use;  // premultiplied, so transparent pixels do not darken the edges
        weight += w;
    }
    sum /= max(weight, 1.0);
    return sum.a > 0.0001 ? float4(sum.rgb / sum.a, sum.a) : float4(0, 0, 0, 0);
}
