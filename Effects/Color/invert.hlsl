// Invert: blends the colour towards its negative.
// Contract: kPSEffectDecl in Native/SceneRenderer/Shaders/LayerShaders.h. e.color = the layer so far, Fetch(uv) = this effect's input picture (the result of the effects before it), e.values = the params below in order.

float4 Effect(EffectInput e)
{
    float k = saturate(e.values.x / 100.0);
    float3 inv = 1.0 - e.color.rgb;
    return float4(lerp(e.color.rgb, inv, k), e.color.a);
}
