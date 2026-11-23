// Gaussian Blur: a true Gaussian, rendered entirely on the GPU.
// sparky:gpu-gaussian   <- marker: the renderer finds this word in the source and blurs the layer's picture BEFORE the effect chain runs
//
// The blur itself is not done here. A pixel shader that is part of a layer's effect chain only sees one pixel at a time and cannot afford a wide kernel, so for this effect the
// renderer (Native/SceneRenderer/Frame/GaussianBlur.cpp) runs real GPU passes first: the picture is reduced 2x2 (exact box filter) while the Gaussian would be wide, then blurred in
// two separable passes (horizontal, vertical) with the hardware's bilinear filter folding two taps into one fetch, all in RGBA16F render targets, premultiplied. The layer is then
// drawn from that result and its effect chain / transition continues on it. Nothing is read back, nothing is rasterized on the CPU.
//
// Contract: kPSEffectDecl in Native/SceneRenderer/Shaders/LayerShaders.h. Here the effect only has to pass the (already blurred) picture on.
float4 Effect(EffectInput e)
{
    return e.color;
}
