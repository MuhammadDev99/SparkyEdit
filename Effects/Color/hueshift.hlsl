// Hue Shift: rotation in the YIQ colour space (luma stays, the chroma plane turns).
// Contract: kPSEffectDecl in Native/SceneRenderer/Shaders/LayerShaders.h. e.color = the layer so far, Fetch(uv) = this effect's input picture (the result of the effects before it), e.values = the params below in order.

float4 Effect(EffectInput e)
{
    float a = radians(e.values.x);
    float cs = cos(a), sn = sin(a);
    float3 c = e.color.rgb;
    float y = dot(c, float3(0.299, 0.587, 0.114));
    float i = dot(c, float3(0.596, -0.274, -0.322));
    float q = dot(c, float3(0.211, -0.523, 0.312));
    float i2 = i * cs - q * sn;
    float q2 = i * sn + q * cs;
    float3 rgb = float3(y + 0.956 * i2 + 0.621 * q2,
                        y - 0.272 * i2 - 0.647 * q2,
                        y - 1.106 * i2 + 1.703 * q2);
    return float4(saturate(rgb), e.color.a);
}
