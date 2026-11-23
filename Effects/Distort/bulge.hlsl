// sparky:frame   <- marker: on a 3D object / 3D particles this effect sees the object's on-screen bounding rectangle as its picture (uv 0..1), not the whole canvas
// Lens Bulge: pixels inside the radius are pushed away from (bulge) or towards (pinch) the centre with a smooth falloff.
// Contract: kPSEffectDecl in Native/SceneRenderer/Shaders/LayerShaders.h. e.color = the layer so far, Fetch(uv) = this effect's input picture (the result of the effects before it), e.values = the params below in order.

float4 Effect(EffectInput e)
{
    float2 centre = e.values.zw;
    float2 d = e.uv - centre;
    d.x *= e.aspect;                                           // round in the picture's own proportions
    float radius = max(0.001, e.values.y / 100.0);
    float r = length(d) / radius;
    float k = e.values.x / 100.0;
    float s = r >= 1.0 ? 1.0 : 1.0 - k * (1.0 - r * r);       // k > 0 samples closer to the centre = magnifies; outside the radius nothing moves
    d *= s;
    d.x /= e.aspect;
    return Fetch(saturate(centre + d));                        // one fetch, no branch around it (derivatives stay valid)
}
