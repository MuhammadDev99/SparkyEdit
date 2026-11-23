// sparky:frame   <- marker: on a 3D object / 3D particles this effect sees the object's on-screen bounding rectangle as its picture (uv 0..1), not the whole canvas
// Vignette: radial darkening towards the corners.
// Contract: kPSEffectDecl in Native/SceneRenderer/Shaders/LayerShaders.h. e.color = the layer so far, Fetch(uv) = this effect's input picture (the result of the effects before it), e.values = the params below in order.

float4 Effect(EffectInput e)
{
    float2 p = (e.uv - 0.5) * 2.0;                         // -1..1 on both axes: the vignette follows the frame's own proportions
    float d = length(p) * 0.7071;                          // 0 in the middle, about 1 at the corners
    float soft = max(0.01, e.values.y / 100.0);
    float v = smoothstep(1.0 - soft, 1.0, d);
    return float4(e.color.rgb * (1.0 - v * saturate(e.values.x / 100.0)), e.color.a);
}
