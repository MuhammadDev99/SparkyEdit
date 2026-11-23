// Brightness & Contrast: contrast pivots around mid grey, brightness is added after.
// Contract: kPSEffectDecl in Native/SceneRenderer/Shaders/LayerShaders.h. e.color = the layer so far, Fetch(uv) = this effect's input picture (the result of the effects before it), e.values = the params below in order.

float4 Effect(EffectInput e)
{
    float b = e.values.x / 100.0;
    float c = 1.0 + e.values.y / 100.0;
    float3 rgb = (e.color.rgb - 0.5) * c + 0.5 + b;
    return float4(saturate(rgb), e.color.a);
}
