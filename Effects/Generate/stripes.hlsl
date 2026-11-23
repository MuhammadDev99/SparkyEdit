// sparky:frame   <- marker: on a 3D object / 3D particles this effect sees the object's on-screen bounding rectangle as its picture (uv 0..1), not the whole canvas
// Stripes. values: x Count (stripes per picture height), y Angle (degrees), z Thickness (% of a period), w Offset (periods).
// values2 = stripe colour, values3 = background colour, values4: x Softness (% of a period), y Scroll (periods per second, GPU animated).
// Contract: kPSEffectDecl in Native/SceneRenderer/Shaders/LayerShaders.h. The pattern is computed per pixel on the GPU from the UV coordinates (no picture is read); the layer's own colour is not used, only its alpha.

// Mixes the two colours by the pattern mask m (1 = colour A). The colours are straight RGBA: their alpha makes a see-through background (or pattern) possible.
float4 Paint(float4 a, float4 b, float m, float baseAlpha)
{
    float alpha = lerp(b.a, a.a, m);
    float3 premul = lerp(b.rgb * b.a, a.rgb * a.a, m);
    return float4(alpha > 1e-5 ? premul / alpha : float3(0, 0, 0), baseAlpha * alpha);
}

float Edge(float x, float duty, float aa)
{
    return saturate(min(x, duty - x) / aa + 0.5);
}

float4 Effect(EffectInput e)
{
    float2 p = (e.uv - 0.5) * float2(e.aspect, 1.0);      // square units: an angle is a true angle
    float a = radians(e.values.y);
    float t = dot(p, float2(cos(a), sin(a))) * max(1.0, e.values.x) + e.values.w + e.time * e.values4.y;

    float duty = saturate(e.values.z / 100.0);
    float aa = max(max(fwidth(t), e.values4.x / 100.0), 1e-5);   // one pixel of anti-aliasing, or the softness when that is wider
    float f = frac(t);
    float m = max(Edge(f, duty, aa), Edge(f - 1.0, duty, aa));

    return Paint(e.values2, e.values3, m, e.color.a);
}
