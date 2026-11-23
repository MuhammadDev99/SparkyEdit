// Sepia: the classic tone matrix, blended by Amount.
// Contract: kPSEffectDecl in Native/SceneRenderer/Shaders/LayerShaders.h. e.color = the layer so far, Fetch(uv) = this effect's input picture (the result of the effects before it), e.values = the params below in order.

float4 Effect(EffectInput e)
{
    float k = saturate(e.values.x / 100.0);
    float3 c = e.color.rgb;
    float3 s = float3(dot(c, float3(0.393, 0.769, 0.189)),
                      dot(c, float3(0.349, 0.686, 0.168)),
                      dot(c, float3(0.272, 0.534, 0.131)));
    return float4(lerp(c, saturate(s), k), e.color.a);
}
