// Tint: duotone-style wash; the colour's alpha is the strength.
// Contract: kPSEffectDecl in Native/SceneRenderer/Shaders/LayerShaders.h. e.color = the layer so far, Fetch(uv) = this effect's input picture (the result of the effects before it), e.values = the params below in order.

// values = linear RGBA: the colour is the tint, its alpha is how strongly it is applied.
float4 Effect(EffectInput e)
{
    float luma = dot(e.color.rgb, float3(0.2126, 0.7152, 0.0722));
    float3 tinted = luma.xxx * e.values.rgb * 2.0;
    return float4(lerp(e.color.rgb, saturate(tinted), saturate(e.values.a)), e.color.a);
}
