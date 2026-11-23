// Temperature & Tint: shifts the channels the way a white balance slider does (warm = more red, less blue; tint = green / magenta).
// Contract: kPSEffectDecl in Native/SceneRenderer/Shaders/LayerShaders.h. e.color = the layer so far, Fetch(uv) = this effect's input picture (the result of the effects before it), e.values = the params below in order.

float4 Effect(EffectInput e)
{
    float t = e.values.x / 100.0;
    float g = e.values.y / 100.0;
    float3 gain = float3(1.0 + 0.30 * t, 1.0 - 0.18 * g, 1.0 - 0.30 * t);
    float3 rgb = e.color.rgb * gain;
    // keep the brightness: the balance should not make the picture lighter or darker
    float l0 = dot(e.color.rgb, float3(0.2126, 0.7152, 0.0722));
    float l1 = max(dot(rgb, float3(0.2126, 0.7152, 0.0722)), 0.0001);
    return float4(saturate(rgb * (l0 / l1)), e.color.a);
}
