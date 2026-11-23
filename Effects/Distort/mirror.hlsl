// sparky:frame   <- marker: on a 3D object / 3D particles this effect sees the object's on-screen bounding rectangle as its picture (uv 0..1), not the whole canvas
// Mirror: folds the picture along its centre line.
// Contract: kPSEffectDecl in Native/SceneRenderer/Shaders/LayerShaders.h. e.color = the layer so far, Fetch(uv) = this effect's input picture (the result of the effects before it), e.values = the params below in order.

float4 Effect(EffectInput e)
{
    float2 uv = e.uv;
    int side = (int)(e.values.x + 0.5);
    if (side == 0 && uv.x > 0.5) uv.x = 1.0 - uv.x;
    else if (side == 1 && uv.x < 0.5) uv.x = 1.0 - uv.x;
    else if (side == 2 && uv.y > 0.5) uv.y = 1.0 - uv.y;
    else if (side == 3 && uv.y < 0.5) uv.y = 1.0 - uv.y;
    return Fetch(saturate(uv));
}
