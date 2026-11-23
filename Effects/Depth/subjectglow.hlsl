// Subject Glow: a soft rim of light around the subject, found from the matte (the picture's own alpha: a Rotoscope cut-out, keyed footage or a PNG cut-out), glowing outward into the background.
// sparky:matte   <- marker: the host says where the matte comes from; FetchMatte / HasMatte come from kPSAuxDecl in Native/SceneRenderer/Shaders/LayerShaders.h. FetchMatte reads the effect's INPUT picture, so this effect samples like one that calls Fetch.
// Contract: kPSEffectDecl in Native/SceneRenderer/Shaders/LayerShaders.h. e.color = the layer so far, e.values = the params below in order.
//
// values : xyzw Glow colour (rgb + unused alpha)
// values2: x Radius (% of the width)   y Intensity (%)   z Falloff (0.3 = long soft tail .. 3 = tight)
//
// The glow is drawn only where the matte is 0 (outside the subject); where the picture is transparent there it is added as light with its own alpha. It spills no further than the picture's own rectangle.
// Without a matte the picture is returned unchanged.

float4 Effect(EffectInput e)
{
    if (HasMatte() < 0.5)
        return e.color;

    float  r    = max(e.values2.x / 100.0, 0.0005);
    float  m0   = FetchMatte(e.uv);
    float  acc  = 0.0;
    float  wsum = 0.0;
    for (int k = 0; k < 24; k++)
    {
        float  t   = (k + 0.5) / 24.0;
        float  ang = k * 2.39996323;                                      // golden angle spiral
        float2 o   = float2(cos(ang), sin(ang)) * sqrt(t) * r;
        o.y       *= e.aspect;
        float  w   = pow(1.0 - t, max(e.values2.z, 0.1));
        acc       += FetchMatte(e.uv + o) * w;
        wsum      += w;
    }
    float g = saturate(acc / max(wsum, 1e-4)) * (1.0 - m0);              // outside the subject only
    g       = saturate(g * e.values2.y / 100.0 * 2.0);

    // light over the picture (straight alpha): a transparent background becomes the glow's colour with alpha g
    float  a  = e.color.a;
    float  ao = g + a * (1.0 - g);
    float3 c  = ao > 0.0001 ? (e.values.rgb * g + e.color.rgb * a * (1.0 - g)) / ao : e.color.rgb;
    return float4(c, ao);
}
