// sparky:frame   <- marker: on a 3D object / 3D particles this effect sees the object's on-screen bounding rectangle as its picture (uv 0..1), not the whole canvas
// Swirl: rotates each pixel around the centre by an angle that fades from Angle in the middle to 0 at the radius.
// Contract: kPSEffectDecl in Native/SceneRenderer/Shaders/LayerShaders.h. e.color = the layer so far, Fetch(uv) = this effect's input picture (the result of the effects before it), e.values = the params below in order.

float4 Effect(EffectInput e)
{
    float2 centre = e.values.zw;
    float2 d = e.uv - centre;
    d.x *= e.aspect;
    float radius = max(0.001, e.values.y / 100.0);
    float r = length(d) / radius;
    float f = saturate(1.0 - r);                               // 0 outside the radius: no rotation there
    float a = radians(e.values.x) * f * f;
    float cs = cos(a), sn = sin(a);
    d = float2(d.x * cs - d.y * sn, d.x * sn + d.y * cs);
    d.x /= e.aspect;
    return Fetch(saturate(centre + d));
}
