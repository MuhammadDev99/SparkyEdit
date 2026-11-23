// Glass Card: the layer becomes a pane of frosted glass over what is UNDER it. The pane is the layer's own alpha. Behind it: the canvas (FetchBackdropBlur), tinted, bent at the rim by the gradient of the
// alpha (a rounded pane acts like a thick lens at its edge), with a fine frost grain and a bright rim on the lit side. Out: straight alpha = the layer's alpha, so the pane keeps its shape and opacity.
// values : xyzw Tint colour (rgb + unused alpha)
// values2: x Blur (% of the CANVAS height)   y Tint amount (%)   z Edge bend (%)   w Edge width (% of the picture height)
// values3: x Rim light (%)   y Frost grain (%)
// sparky:backdrop
// sparky:backdrop-reach 14
// The effect reads the alpha around the pixel (Fetch with offsets), so it is a pass head: it works on the layer's own picture. Without a backdrop it returns the plain layer.

float4 Effect(EffectInput e)
{
    if (HasBackdrop() < 0.5)
        return e.color;

    float3 tint  = e.values.rgb;
    float  blur  = e.values2.x / 100.0;
    float  tintA = saturate(e.values2.y / 100.0);
    float  bend  = e.values2.z / 100.0;
    float  w     = max(e.values2.w / 100.0, 0.002);
    float  rim   = e.values3.x / 100.0;
    float  grain = e.values3.y / 100.0;

    // the edge of the pane: the alpha gradient over +-w (picture heights); it points into the pane
    float2 px = float2(w / max(e.aspect, 0.1), w);
    float  aR = Fetch(e.uv + float2(px.x, 0.0)).a;
    float  aL = Fetch(e.uv - float2(px.x, 0.0)).a;
    float  aD = Fetch(e.uv + float2(0.0, px.y)).a;
    float  aU = Fetch(e.uv - float2(0.0, px.y)).a;
    float2 grad = float2(aR - aL, aD - aU);
    float  edge = saturate(length(grad));

    // frost: a fine noise bends every lookup a little
    float2 gp = float2(e.uv.x * e.aspect, e.uv.y) * 260.0;
    float2 gn = float2(SpPerlin(gp), SpPerlin(gp + float2(7.3, 1.9)));

    float2 off = grad * (bend * w * 3.0) * float2(1.0 / max(e.aspect, 0.1), 1.0) + gn * (grain * 0.004);
    float3 glass = FetchBackdropBlur(e.uv + off, blur).rgb;
    glass = lerp(glass, tint * SpLuma(glass) * 1.15 + tint * 0.15, tintA);

    // the rim: bright where the outward edge faces the light (top left)
    float2 outward = -grad / max(length(grad), 1e-4);
    float  facing  = saturate(dot(outward, normalize(float2(-0.6, -0.8))) * 0.5 + 0.5);
    glass += rim * edge * (0.25 + 0.75 * facing) * 0.6;

    return float4(saturate(glass), e.color.a);
}
