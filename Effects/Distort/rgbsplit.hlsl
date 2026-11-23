// RGB Split: samples its input picture three times.
// Contract: kPSEffectDecl in Native/SceneRenderer/Shaders/LayerShaders.h. e.color = the layer so far, Fetch(uv) = this effect's input picture (the result of the effects before it), e.values = the params below in order.

float4 Effect(EffectInput e)
{
    float a = radians(e.values.y);
    float2 dir = float2(cos(a), sin(a)) * (e.values.x / 100.0);
    dir.y *= e.aspect;
    float4 r = Fetch(saturate(e.uv + dir));
    float4 g = Fetch(e.uv);
    float4 b = Fetch(saturate(e.uv - dir));
    return float4(r.r, g.g, b.b, max(g.a, max(r.a, b.a)));
}
