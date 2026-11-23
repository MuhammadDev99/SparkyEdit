// Posterize: quantises each channel to N levels.
// Contract: kPSEffectDecl in Native/SceneRenderer/Shaders/LayerShaders.h. e.color = the layer so far, Fetch(uv) = this effect's input picture (the result of the effects before it), e.values = the params below in order.

float4 Effect(EffectInput e)
{
    float n = max(2.0, floor(e.values.x + 0.5)) - 1.0;
    float3 q = floor(e.color.rgb * n + 0.5) / n;
    return float4(lerp(e.color.rgb, q, saturate(e.values.y / 100.0)), e.color.a);
}
