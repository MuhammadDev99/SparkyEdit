// Pixelate: blocks across the picture, aspect-corrected.
// Contract: kPSEffectDecl in Native/SceneRenderer/Shaders/LayerShaders.h. e.color = the layer so far, Fetch(uv) = this effect's input picture (the result of the effects before it), e.values = the params below in order.

float4 Effect(EffectInput e)
{
    float across = max(2.0, e.values.x);
    float2 grid = float2(across, across / max(e.aspect, 0.01));
    float2 uv = (floor(e.uv * grid) + 0.5) / grid;
    float4 c = Fetch(saturate(uv));
    return float4(c.rgb, c.a);
}
