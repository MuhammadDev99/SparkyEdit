// LUT: grades the picture through one 3D LUT of the user's LUT library (the "userluts" set = UserLuts.Folder, one slice per imported .cube; slice 0 is None, the identity).
// values.x = the slice (written by the "lut" control), values.y = Amount in %. A set that is not loaded, or a slice that is gone, leaves the picture as it is.
// Contract: kPSEffectDecl in Native/SceneRenderer/Shaders/LayerShaders.h.

float4 Effect(EffectInput e)
{
    int   slice  = (int)(e.values.x + 0.5);
    float amount = saturate(e.values.y / 100.0);
    int   n      = (int)SpTexSlices(SPARKY_TEX_USERLUTS);
    float size   = SpLutSize(SPARKY_TEX_USERLUTS);
    if (slice <= 0 || slice >= n || size < 2.0 || amount <= 0.0)
        return e.color;
    float3 rgb    = saturate(e.color.rgb);
    float3 graded = SpLutAt(SPARKY_TEX_USERLUTS, slice, rgb, size);
    return float4(lerp(rgb, graded, amount), e.color.a);
}
