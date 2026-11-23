// Wave: horizontal sine displacement, animated by e.time.
// Contract: kPSEffectDecl in Native/SceneRenderer/Shaders/LayerShaders.h. e.color = the layer so far, Fetch(uv) = this effect's input picture (the result of the effects before it), e.values = the params below in order.

float4 Effect(EffectInput e)
{
    float phase = e.uv.y * e.values.y * 6.2831853 + e.time * e.values.z * 3.0;
    float2 uv = e.uv + float2(sin(phase) * e.values.x / 100.0, 0.0);
    return Fetch(saturate(uv));
}
