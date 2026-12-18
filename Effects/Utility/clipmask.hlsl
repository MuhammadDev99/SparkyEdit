// sparky:cuts    <- marker: this effect turns parts of the picture transparent; on a 3D object its depth must not stay in the scene where the picture was cut away (see isoOwnDepthWanted in Native/SceneRenderer/Frame/RenderCanvas.cpp)
// Mask: the clip shows only inside its mask. The effect itself makes the picture fully transparent; the host flips the mask's Invert (SceneBuilder, ClipMask) so the generated
// strength / mask mix (lerp(original, this, coverage)) applies it OUTSIDE the shape: inside the shape the original stays, outside it goes transparent, the edge is the mask's feather.
// On a sequence clip the scene builder maps the shape from the sequence's frame into each layer's picture (ClipMask.ToLayer), so one shape cuts the whole group.
// Contract: kPSEffectDecl in Native/SceneRenderer/Shaders/LayerShaders.h.

float4 Effect(EffectInput e)
{
    return float4(e.color.rgb, 0.0);
}
