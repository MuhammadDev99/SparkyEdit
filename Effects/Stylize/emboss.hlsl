// Emboss: the difference of two taps on opposite sides, along the light direction, added to mid grey.
// Contract: kPSEffectDecl in Native/SceneRenderer/Shaders/LayerShaders.h. e.color = the layer so far, Fetch(uv) = this effect's input picture (the result of the effects before it), e.values = the params below in order.

float4 Effect(EffectInput e)
{
    float a = radians(e.values.y);
    float2 d = float2(cos(a) / e.aspect, sin(a)) / 1080.0 * 1.5;
    float3 p = Fetch(saturate(e.uv + d)).rgb;
    float3 n = Fetch(saturate(e.uv - d)).rgb;
    float h = dot(p - n, float3(0.2126, 0.7152, 0.0722)) * (e.values.x / 100.0) * 2.0;
    float3 grey = (0.5 + h).xxx;
    float3 colored = saturate(e.color.rgb + h);
    return float4(saturate(lerp(grey, colored, saturate(e.values.z / 100.0))), e.color.a);
}
