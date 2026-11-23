// Film Grain: hashed per-cell noise that re-rolls 24 times a second.
// Contract: kPSEffectDecl in Native/SceneRenderer/Shaders/LayerShaders.h. e.color = the layer so far, Fetch(uv) = this effect's input picture (the result of the effects before it), e.values = the params below in order.

float Hash(float2 p)
{
    float3 p3 = frac(float3(p.xyx) * 0.1031);
    p3 += dot(p3, p3.yzx + 33.33);
    return frac((p3.x + p3.y) * p3.z);
}

float4 Effect(EffectInput e)
{
    float2 cell = floor(e.uv * float2(e.aspect, 1.0) * (1080.0 / max(0.5, e.values.y)));
    float frame = floor(e.time * 24.0);                    // the grain changes 24 times a second
    float n = Hash(cell + frame * 17.0) - 0.5;
    return float4(saturate(e.color.rgb + n * (e.values.x / 100.0)), e.color.a);
}
