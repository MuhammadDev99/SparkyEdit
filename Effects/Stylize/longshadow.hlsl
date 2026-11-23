// Long Shadow: every visible pixel casts a flat shadow along a direction. A pixel is shadowed when walking back against the direction
// reaches a visible pixel within the length; the Fade lets it die out towards the end of the length.
// Contract: kPSEffectDecl in Native/SceneRenderer/Shaders/LayerShaders.h. e.color = the layer so far, Fetch(uv) = this effect's input picture (the result of the effects before it), e.values = the params below in order.
//
// values = shadow colour (rgb + opacity); values2: x Direction (degrees, 0 = up, clockwise: 135 = down right), y Length (% of the width), z Fade (%).
// sparky:pad     <- marker: the scene builder draws the picture's quad BIGGER (floats 7, 8 = room per side; EffectReach.cs s_extents works the room out from this effect's parameters),
//                   so e.uv is outside 0..1 in the room around the picture and the effect is NOT confined to the picture's rectangle. Float 7 and 8 are taken, later parameters start at float 9.
// The shadow is NOT confined to the picture: it is drawn into the room around it (sparky:pad). SrcAlpha reads the picture only inside 0..1, so the room is empty (transparent) input.

float SrcAlpha(float2 uv)
{
    float inside = (uv.x >= 0.0 && uv.x <= 1.0 && uv.y >= 0.0 && uv.y <= 1.0) ? 1.0 : 0.0;
    return Fetch(saturate(uv)).a * inside;
}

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
    float2 reach = dir * (e.values2.y / 100.0);
    reach.y *= e.aspect;
    float fade = saturate(e.values2.z / 100.0);

    float cov = 0.0;
    for (int k = 0; k < 96; k++)
    {
        float t = k / 95.0;                                // 0 = at the pixel itself, 1 = at the end of the length
        cov = max(cov, SrcAlpha(e.uv - reach * t) * (1.0 - fade * t));
    }

    float4 shadow = float4(e.values.rgb, saturate(e.values.a) * cov);
    return Over(e.color, shadow);
}
