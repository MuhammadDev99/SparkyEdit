// Outline: a ring of the chosen colour around the edge of the visible pixels, outside of it, inside of it, or half and half.
// Contract: kPSEffectDecl in Native/SceneRenderer/Shaders/LayerShaders.h. e.color = the layer so far, Fetch(uv) = this effect's input picture (the result of the effects before it), e.values = the params below in order.
//
// values = outline colour (rgb + opacity); values2: x Width (% of the picture width), y Position (0 outside, 1 inside, 2 center).
// sparky:pad     <- marker: the scene builder draws the picture's quad BIGGER (floats 7, 8 = room per side; EffectReach.cs s_extents works the room out from this effect's parameters),
//                   so e.uv is outside 0..1 in the room around the picture and the effect is NOT confined to the picture's rectangle. Float 7 and 8 are taken, later parameters start at float 9.
// Outside and Center are drawn into the room around the picture (sparky:pad), so they show on a picture that has no transparent margin too.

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

// The largest alpha inside the disc of radius r around uv (r = a fraction of the width): 6 rings, each with more taps than the one inside it.
float Dilate(float2 uv, float r, float aspect)
{
    float m = SrcAlpha(uv);
    for (int ring = 1; ring <= 6; ring++)
    {
        float rad = r * ring / 6.0;
        int n = 8 * ring;
        for (int k = 0; k < n; k++)
        {
            float a = (k + 0.5 * ring) * (6.2831853 / n);
            float2 o = float2(cos(a), sin(a)) * rad;
            o.y *= aspect;
            m = max(m, SrcAlpha(uv + o));
        }
    }
    return m;
}

// The smallest alpha inside the same disc.
float Erode(float2 uv, float r, float aspect)
{
    float m = SrcAlpha(uv);
    for (int ring = 1; ring <= 6; ring++)
    {
        float rad = r * ring / 6.0;
        int n = 8 * ring;
        for (int k = 0; k < n; k++)
        {
            float a = (k + 0.5 * ring) * (6.2831853 / n);
            float2 o = float2(cos(a), sin(a)) * rad;
            o.y *= aspect;
            m = min(m, SrcAlpha(uv + o));
        }
    }
    return m;
}

float4 Effect(EffectInput e)
{
    float w = e.values2.x / 100.0;
    int pos = (int)(e.values2.y + 0.5);
    float rOut = pos == 0 ? w : (pos == 2 ? w * 0.5 : 0.0);
    float rIn  = pos == 1 ? w : (pos == 2 ? w * 0.5 : 0.0);
    float strength = saturate(e.values.a);

    float4 c = e.color;

    if (rIn > 0.00001)
    {
        // the pixels of the picture that lie within the width of its edge take the outline colour
        float er = Erode(e.uv, rIn, e.aspect);
        float edge = saturate(1.0 - er / max(c.a, 0.0001));
        c.rgb = lerp(c.rgb, e.values.rgb, edge * strength);
    }

    if (rOut > 0.00001)
    {
        // the outline is painted behind the picture, where the picture is within reach of a visible pixel
        float m = Dilate(e.uv, rOut, e.aspect);
        c = Over(c, float4(e.values.rgb, strength * m));
    }

    return c;
}
