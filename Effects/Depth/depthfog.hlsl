// Depth Fog: atmospheric haze that grows with distance, so the far background sinks into fog and the subject stays clear.
// sparky:depth   <- marker: the host decodes the clip's depth (Depth panel) and gives the effect FetchDepth / DepthNormal / HasDepth (Native/SceneRenderer/Shaders/LayerShaders.h, kPSAuxDecl)
// sparky:pointwise
// Contract: kPSEffectDecl in Native/SceneRenderer/Shaders/LayerShaders.h. e.color = the layer so far, e.values = the params below in order.
//
// values : xyzw Fog colour (rgb + strength)
// values2: x Density (%)   y Start (% of the depth range)   z End (% of the depth range)   w Height (%: 0 = fog everywhere, 100 = fog only low in the frame, like ground mist)
//
// Without depth (HasDepth() = 0) the picture is returned unchanged: the effect shows the hint in the Effect Controls panel instead of a wrong fog.

float4 Effect(EffectInput e)
{
    if (HasDepth() < 0.5)
        return e.color;

    float d     = FetchDepth(e.uv);                                    // 0 = near ... 1 = far
    float start = e.values2.y / 100.0;
    float end   = max(e.values2.z / 100.0, start + 0.01);
    float t     = SpSmootherstep(start, end, d);
    float f     = 1.0 - exp(-e.values2.x / 100.0 * 4.0 * t);           // Beer-Lambert: density 100 % = 4 optical depths at the far end
    f          *= lerp(1.0, saturate(e.uv.y * 1.4 - 0.2), saturate(e.values2.w / 100.0));
    f           = saturate(f * e.values.w);
    return float4(lerp(e.color.rgb, e.values.rgb, f), e.color.a);
}
