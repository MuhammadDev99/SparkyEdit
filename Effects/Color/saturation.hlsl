// Saturation: 0 = grey, 100 = unchanged, above = more vivid.
// Contract: kPSEffectDecl in Native/SceneRenderer/Shaders/LayerShaders.h. e.color = the layer so far, Fetch(uv) = this effect's input picture (the result of the effects before it), e.values = the params below in order.

float4 Effect(EffectInput e)
{
    float s = max(0.0, e.values.x / 100.0);
    float luma = dot(e.color.rgb, float3(0.2126, 0.7152, 0.0722));
    return float4(saturate(lerp(luma.xxx, e.color.rgb, s)), e.color.a);
}
