// sparky:frame   <- marker: on a 3D object / 3D particles this effect sees the object's on-screen bounding rectangle as its picture (uv 0..1), not the whole canvas
// Checkerboard. values: x Count (cells per picture height), y Angle (degrees), z Offset (cells).
// values2 = colour 1, values3 = colour 2, values4: x Softness (% of a cell), y Scroll (cells per second, GPU animated).
// Contract: kPSEffectDecl in Native/SceneRenderer/Shaders/LayerShaders.h. The pattern is computed per pixel on the GPU from the UV coordinates (no picture is read); the layer's own colour is not used, only its alpha.

// Mixes the two colours by the pattern mask m (1 = colour A). The colours are straight RGBA: their alpha makes a see-through background (or pattern) possible.
float4 Paint(float4 a, float4 b, float m, float baseAlpha)
{
    float alpha = lerp(b.a, a.a, m);
    float3 premul = lerp(b.rgb * b.a, a.rgb * a.a, m);
    return float4(alpha > 1e-5 ? premul / alpha : float3(0, 0, 0), baseAlpha * alpha);
}

float Tri(float x)   // a triangle wave over a period of two cells, 0..1; it crosses 0.5 at every cell edge
{
    return abs(frac(x * 0.5) * 2.0 - 1.0);
}

float4 Effect(EffectInput e)
{
    float2 p = (e.uv - 0.5) * float2(e.aspect, 1.0);
    float a = radians(e.values.y);
    float2 r = float2(p.x * cos(a) + p.y * sin(a), -p.x * sin(a) + p.y * cos(a));
    float2 g = r * max(1.0, e.values.x) + float2(e.values.z + e.time * e.values4.y, 0.0);

    // two square waves (+1 / -1) multiplied: the sign says which colour the cell has. Each wave is smoothed over one pixel (or the softness) so the edges are anti-aliased.
    float2 aa = max(max(fwidth(g), e.values4.x / 100.0), 1e-5);
    float sx = clamp((Tri(g.x) - 0.5) / aa.x, -1.0, 1.0);
    float sy = clamp((Tri(g.y) - 0.5) / aa.y, -1.0, 1.0);
    float m = 0.5 + 0.5 * sx * sy;

    return Paint(e.values2, e.values3, m, e.color.a);
}
