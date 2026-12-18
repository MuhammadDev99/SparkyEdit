// Levels: input black / white stretch the range, gamma bends the midtones (out = in ^ (1 / gamma), so above 1 is brighter), output black / white squeeze the result. Values are 0..255.
// Contract: kPSEffectDecl in Native/SceneRenderer/Shaders/LayerShaders.h. e.values = the params below in order.

float4 Effect(EffectInput e)
{
    float inBlack  = e.values.x / 255.0;
    float inWhite  = e.values.y / 255.0;
    float gamma    = max(e.values.z, 0.01);
    float outBlack = e.values.w / 255.0;
    float outWhite = e.values2.x / 255.0;

    float range = inWhite - inBlack;
    range = abs(range) < (1.0 / 255.0) ? (range < 0.0 ? -1.0 / 255.0 : 1.0 / 255.0) : range; // black and white on top of each other: a hard step, never a division by zero
    float3 c = saturate((e.color.rgb - inBlack) / range);
    c = pow(c, 1.0 / gamma);
    c = lerp(outBlack, outWhite, c);
    return float4(saturate(c), e.color.a);
}
