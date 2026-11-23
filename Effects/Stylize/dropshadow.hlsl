// Drop Shadow: the picture's alpha, shifted and blurred, painted behind the picture.
// Contract: kPSEffectDecl in Native/SceneRenderer/Shaders/LayerShaders.h. e.color = the layer so far, Fetch(uv) = this effect's input picture (the result of the effects before it), e.values = the params below in order.
//
// values = shadow colour (rgb + opacity); values2: x Direction (degrees, 0 = up, clockwise: 135 = down right), y Distance (% of the width),
// z Softness (% of the width); values3: y Shadow Only (0 / 1) (float 9: floats 7, 8 are the room, see sparky:pad).
// sparky:pad     <- marker: the scene builder draws the picture's quad BIGGER (floats 7, 8 = room per side; EffectReach.cs s_extents works the room out from this effect's parameters),
//                   so e.uv is outside 0..1 in the room around the picture and the effect is NOT confined to the picture's rectangle. Float 7 and 8 are taken, later parameters start at float 9.
// The shadow is NOT confined to the picture: it is drawn into the room around it (sparky:pad). SrcAlpha reads the picture only inside 0..1, so the room is empty (transparent) input.

// The picture's alpha at uv; outside the picture it is 0 (Fetch clamps at the edges, which would smear the edge pixels outwards).
float SrcAlpha(float2 uv)
{
    float inside = (uv.x >= 0.0 && uv.x <= 1.0 && uv.y >= 0.0 && uv.y <= 1.0) ? 1.0 : 0.0;
    return Fetch(saturate(uv)).a * inside;
}

// 'top' over 'bottom', both straight alpha.
float4 Over(float4 top, float4 bottom)
{
    float a = top.a + bottom.a * (1.0 - top.a);
    float3 c = (top.rgb * top.a + bottom.rgb * bottom.a * (1.0 - top.a)) / max(a, 0.00001);
    return float4(a > 0.00001 ? c : float3(0, 0, 0), a);
}

float4 Effect(EffectInput e)
{
    float ang = radians(e.values2.x);
    float2 dir = float2(sin(ang), -cos(ang));
    float2 off = dir * (e.values2.y / 100.0);
    off.y *= e.aspect;                                   // the distance is a fraction of the width: in uv-y it is `aspect` times more

    float r = e.values2.z / 100.0;
    float cov = 0.0;
    for (int k = 0; k < 40; k++)                         // a golden-angle disc blur (all taps on one point when the softness is 0)
    {
        float t = (k + 0.5) / 40.0;
        float a = k * 2.39996323;
        float2 o = float2(cos(a), sin(a)) * sqrt(t) * r;
        o.y *= e.aspect;
        cov += SrcAlpha(e.uv - off + o);
    }
    cov /= 40.0;

    float4 shadow = float4(e.values.rgb, saturate(e.values.a) * cov);
    if (e.values3.y > 0.5)
        return shadow;
    return Over(e.color, shadow);
}
