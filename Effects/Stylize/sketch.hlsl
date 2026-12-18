// Pencil / Graphite Sketch: crosshatch strokes + Sobel contours on textured paper.
// values : xyzw Ink Color
// values2: xyzw Paper Color
// values3: x Edge Strength (%)   y Hatch Density (%)   z Color Mix (%)   w Paper Grain (%)
// values4: x Boil FPS            y Mix (%)
// sparky:frame

float4 Effect(EffectInput e)
{
    float edgeStr = e.values3.x / 100.0;
    float density = e.values3.y / 100.0;
    float colMix  = saturate(e.values3.z / 100.0);
    float grain   = saturate(e.values3.w / 100.0);
    float boilFps = e.values4.x;
    float mixAmt  = saturate(e.values4.y / 100.0);

    float boil = (boilFps > 0.5) ? floor(e.time * boilFps) * 1.37 : 0.0;
    float2 px = float2(1.0 / (1280.0 * max(e.aspect, 0.1)), 1.0 / 720.0) * 1.4;

    float3 src = e.color.rgb;
    float luma = SpLuma(src);

    // Sobel contour lines
    float tl = SpLuma(Fetch(saturate(e.uv + float2(-px.x, -px.y))).rgb);
    float tr = SpLuma(Fetch(saturate(e.uv + float2( px.x, -px.y))).rgb);
    float bl = SpLuma(Fetch(saturate(e.uv + float2(-px.x,  px.y))).rgb);
    float br = SpLuma(Fetch(saturate(e.uv + float2( px.x,  px.y))).rgb);
    float ml = SpLuma(Fetch(saturate(e.uv + float2(-px.x,   0.0))).rgb);
    float mr = SpLuma(Fetch(saturate(e.uv + float2( px.x,   0.0))).rgb);
    float tc = SpLuma(Fetch(saturate(e.uv + float2(  0.0, -px.y))).rgb);
    float bc = SpLuma(Fetch(saturate(e.uv + float2(  0.0,  px.y))).rgb);

    float gx = (-tl - 2.0 * ml - bl + tr + 2.0 * mr + br);
    float gy = (-tl - 2.0 * tc - tr + bl + 2.0 * bc + br);
    float edge = saturate(length(float2(gx, gy)) * 1.8 * edgeStr);

    // Multi-angle graphite crosshatching
    float2 p = float2(e.uv.x * e.aspect, e.uv.y) * (160.0 * density);
    float n = (SpPerlin(p * 0.08 + boil) - 0.5) * 1.8;

    float h1 = smoothstep(0.35, 0.85, sin(p.x + p.y + n) * 0.5 + 0.5) * (1.0 - smoothstep(0.35, 0.82, luma));
    float h2 = smoothstep(0.35, 0.85, sin(p.x - p.y - n) * 0.5 + 0.5) * (1.0 - smoothstep(0.15, 0.58, luma));
    float h3 = smoothstep(0.40, 0.85, sin(p.y * 1.4 + n) * 0.5 + 0.5) * (1.0 - smoothstep(0.02, 0.35, luma));

    float ink = saturate(max(edge, max(h1 * 0.65, max(h2 * 0.78, h3 * 0.9))));

    float paperNoise = (SpFbm(e.uv * float2(e.aspect, 1.0) * 55.0 + boil * 0.1, 3) - 0.5) * 0.12 * grain;
    float3 paper = saturate(e.values2.rgb + paperNoise);
    float3 pencil = lerp(paper, e.values.rgb, ink);
    pencil = lerp(pencil, pencil * lerp(float3(1.0, 1.0, 1.0), src * 1.25, colMix), colMix);

    return float4(lerp(src, saturate(pencil), mixAmt), e.color.a);
}
