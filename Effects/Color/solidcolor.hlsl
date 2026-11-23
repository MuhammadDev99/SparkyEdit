// Solid Color: every pixel that is not transparent gets the colour (a silhouette); the alpha of the picture is kept, so soft edges stay soft.
// Contract: kPSEffectDecl in Native/SceneRenderer/Shaders/LayerShaders.h. e.color = the layer so far, Fetch(uv) = this effect's input picture (the result of the effects before it), e.values = the params below in order.

// values = linear RGBA: the colour, its alpha is how strongly it replaces the picture's own colour (like Tint).
float4 Effect(EffectInput e)
{
    return float4(lerp(e.color.rgb, e.values.rgb, saturate(e.values.a)), e.color.a);
}
