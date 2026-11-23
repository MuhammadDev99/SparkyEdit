// sparky:frame   <- marker: on a 3D object / 3D particles this effect sees the object's on-screen bounding rectangle as its picture (uv 0..1), not the whole canvas
// Gradient. values: x Angle (degrees), y Repeat (ramps across the picture; above 1 it goes back and forth), z Offset (periods).
// values2 = start colour, values3 = end colour, values4: x Scroll (periods per second, GPU animated).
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
    float a = radians(e.values.x);
    float2 dir = float2(cos(a), sin(a));
    // 0..1 across the picture along the direction (its extent along dir is |cos| * aspect + |sin|)
    float extent = max(abs(dir.x) * e.aspect + abs(dir.y), 1e-4);
    float t = dot(p, dir) / extent + 0.5 + e.values.z + e.time * e.values4.x;

    float rep = max(1.0, e.values.y);
    float u = t * rep;
    float m = rep > 1.5 ? abs(frac(u * 0.5) * 2.0 - 1.0) : saturate(t);

    // the first colour is the start of the ramp (m = 0), the second its end
    return Paint(e.values3, e.values2, m, e.color.a);
}
