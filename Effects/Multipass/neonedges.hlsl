// Neon Edge Glow: Sobel contour extraction + multi-pass HDR neon bloom.
// values : xyzw Color 1
// values2: xyzw Color 2
// values3: x Threshold (%)   y Intensity (%)   z Glow (%)   w Background (%)
// values4: x Hue Cycle (%)
// sparky:multipass
// sparky:linear

float4 Edges(EffectInput e)
{
    float2 px = PassTexel();
    float tl = SpLuma(Fetch(e.uv + float2(-px.x, -px.y)).rgb);
    float tr = SpLuma(Fetch(e.uv + float2( px.x, -px.y)).rgb);
    float bl = SpLuma(Fetch(e.uv + float2(-px.x,  px.y)).rgb);
    float br = SpLuma(Fetch(e.uv + float2( px.x,  px.y)).rgb);
    float ml = SpLuma(Fetch(e.uv + float2(-px.x,   0.0)).rgb);
    float mr = SpLuma(Fetch(e.uv + float2( px.x,   0.0)).rgb);
    float tc = SpLuma(Fetch(e.uv + float2(  0.0, -px.y)).rgb);
    float bc = SpLuma(Fetch(e.uv + float2(  0.0,  px.y)).rgb);

    float gx = (-tl - 2.0 * ml - bl + tr + 2.0 * mr + br);
    float gy = (-tl - 2.0 * tc - tr + bl + 2.0 * bc + br);
    float mag = length(float2(gx, gy));

    float thr = e.values3.x / 100.0;
    float edge = smoothstep(thr * 0.5, thr + 0.35, mag);

    float3 c1 = SpSrgbToLinear(max(e.values.rgb, 0.0));
    float3 c2 = SpSrgbToLinear(max(e.values2.rgb, 0.0));
    float3 grad = lerp(c1, c2, saturate(e.uv.x * 0.65 + e.uv.y * 0.35));
    float hue = e.time * (e.values4.x / 100.0) * 1.5;
    if (abs(hue) > 0.001)
        grad = max(SpHueRotate(grad, hue), 0.0);

    return float4(grad * edge * (e.values3.y / 100.0), 1.0);
}

float4 Bloom(EffectInput e)
{
    float2 px = PassTexel() * 2.2;
    float3 sum = float3(0.0, 0.0, 0.0);
    float wSum = 0.0;
    [unroll] for (int y = -1; y <= 1; y++)
    {
        [unroll] for (int x = -1; x <= 1; x++)
        {
            float w = exp(-0.35 * (float)(x * x + y * y));
            sum += Fetch(e.uv + float2(x, y) * px).rgb * w;
            wSum += w;
        }
    }
    return float4(sum / wSum, 1.0);
}

float4 Final(EffectInput e)
{
    float glow = e.values3.z / 100.0;
    float bg   = saturate(e.values3.w / 100.0);

    float3 lin = SpSrgbToLinear(max(e.color.rgb, 0.0)) * bg;
    float3 crisp = FetchPass(SPARKY_PASS_EDGES, e.uv).rgb;
    float3 halo  = FetchPass(SPARKY_PASS_BLOOM, e.uv).rgb * glow;

    float3 outLin = lin + (crisp + halo) * e.color.a;
    outLin = SpTonemapAgx(max(outLin, 0.0) * 1.15);
    float3 rgb = SpLinearToSrgb(saturate(outLin));
    rgb = SpDither8(rgb, SpUvToPixel(e.uv, e.aspect, 1080.0));
    return float4(rgb, e.color.a);
}
