// Curves: the RGB curve on every channel, then each channel's own curve. The curves are the effect's DATA (the "curve" control of curves.speffect), read with SparkyCurve: block 0 = RGB, 1 = R, 2 = G, 3 = B
// (the order the channels are declared in). A missing block is the straight line, so the effect does nothing until a curve is bent.
// Contract: kPSEffectDecl in Native/SceneRenderer/Shaders/LayerShaders.h. e.color = the layer so far (straight alpha, display values).

float4 Effect(EffectInput e)
{
    float3 c = saturate(e.color.rgb);
    c = float3(SparkyCurve(e, 0, c.r), SparkyCurve(e, 0, c.g), SparkyCurve(e, 0, c.b));
    c = float3(SparkyCurve(e, 1, c.r), SparkyCurve(e, 2, c.g), SparkyCurve(e, 3, c.b));
    return float4(saturate(c), e.color.a);
}
