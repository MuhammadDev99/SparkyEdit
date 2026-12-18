// Channel Mixer: swap and scale RGBA/Luminance channels.
// sparky:pointwise
//
// values  : x Red Source (0..6)  y Green Source (0..6)  z Blue Source (0..6)  w Alpha Source (0..5)
// values2 : x Red Gain (%)  y Green Gain (%)  z Blue Gain (%)  w Mix (%)

float PickRgbChannel(float4 c, float luma, int src)
{
    if (src == 0) return c.r;
    if (src == 1) return c.g;
    if (src == 2) return c.b;
    if (src == 3) return c.a;
    if (src == 4) return luma;
    if (src == 5) return 0.0;
    return 1.0;
}

float PickAlphaChannel(float4 c, float luma, int src)
{
    if (src == 0) return c.a;
    if (src == 1) return luma;
    if (src == 2) return c.r;
    if (src == 3) return c.g;
    if (src == 4) return c.b;
    return 1.0;
}

float4 Effect(EffectInput e)
{
    float mixA = saturate(e.values2.w / 100.0);
    if (mixA < 0.002)
        return e.color;

    int rSrc = (int)(e.values.x + 0.5);
    int gSrc = (int)(e.values.y + 0.5);
    int bSrc = (int)(e.values.z + 0.5);
    int aSrc = (int)(e.values.w + 0.5);

    float rGain = e.values2.x / 100.0;
    float gGain = e.values2.y / 100.0;
    float bGain = e.values2.z / 100.0;

    float luma = SpLuma(e.color.rgb);
    float r = PickRgbChannel(e.color, luma, rSrc) * rGain;
    float g = PickRgbChannel(e.color, luma, gSrc) * gGain;
    float b = PickRgbChannel(e.color, luma, bSrc) * bGain;
    float a = PickAlphaChannel(e.color, luma, aSrc);

    float4 mixed = float4(saturate(float3(r, g, b)), saturate(a));
    return lerp(e.color, mixed, mixA);
}
