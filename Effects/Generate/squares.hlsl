// sparky:frame   <- marker: on a 3D object / 3D particles this effect sees the object's on-screen bounding rectangle as its picture (uv 0..1), not the whole canvas
// Squares. values: x Count (cells per picture height), y Size (% of a cell), z Angle (degrees), w Offset (cells).
// values2 = square colour, values3 = background colour, values4: x Softness (% of a cell), y Scroll (cells per second, GPU animated).
// Contract: kPSEffectDecl in Native/SceneRenderer/Shaders/LayerShaders.h. The pattern is computed per pixel on the GPU from the UV coordinates (no picture is read); the layer's own colour is not used, only its alpha.

// Mixes the two colours by the pattern mask m (1 = colour A). The colours are straight RGBA: their alpha makes a see-through background (or pattern) possible.
float4 Paint(float4 a, float4 b, float m, float baseAlpha)
{
    float alpha = lerp(b.a, a.a, m);
    float3 premul = lerp(b.rgb * b.a, a.rgb * a.a, m);
    return float4(alpha > 1e-5 ? premul / alpha : float3(0, 0, 0), baseAlpha * alpha);
}

float4 Effect(EffectInput e)
{
    float2 p = (e.uv - 0.5) * float2(e.aspect, 1.0);
    float a = radians(e.values.z);
    float2 r = float2(p.x * cos(a) + p.y * sin(a), -p.x * sin(a) + p.y * cos(a));
    float2 g = r * max(1.0, e.values.x) + float2(e.values.w + e.time * e.values4.y, 0.0);

    float halfSide = saturate(e.values.y / 100.0) * 0.5;   // half the square's side, in cells
    float2 d = halfSide - abs(frac(g) - 0.5);              // > 0 inside the square (distance to its nearest edge)
    float2 aa = max(max(fwidth(g), e.values4.x / 100.0), 1e-5);
    float2 m2 = saturate(d / aa + 0.5);

    return Paint(e.values2, e.values3, m2.x * m2.y, e.color.a);
}
