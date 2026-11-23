// sparky:frame   <- marker: on a 3D object / 3D particles this effect sees the object's on-screen bounding rectangle as its picture (uv 0..1), not the whole canvas
// Zoom Blur: averages taps along the line from each pixel to the centre.
// Contract: kPSEffectDecl in Native/SceneRenderer/Shaders/LayerShaders.h. e.color = the layer so far, Fetch(uv) = this effect's input picture (the result of the effects before it), e.values = the params below in order.

float4 Effect(EffectInput e)
{
    float amt = e.values.x / 100.0;
    if (amt < 0.0001)
        return e.color;
    float2 centre = e.values.yz;
    int n = (int)clamp(e.values.w, 6.0, 48.0);
    float2 dir = centre - e.uv;
    float4 sum = 0;
    for (int k = 0; k < 48; k++)
    {
        if (k >= n) break;
        float t = (k + 0.5) / n;
        float4 s = Fetch(saturate(e.uv + dir * (t * amt * 2.0)));
        sum += float4(s.rgb * s.a, s.a);
    }
    sum /= n;
    return sum.a > 0.0001 ? float4(sum.rgb / sum.a, sum.a) : float4(0, 0, 0, 0);
}
