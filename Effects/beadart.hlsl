// sparky:linear
// Glossy fuse-bead mosaic
float4 Effect(EffectInput e)
{
    float beadPx = e.Param(0, 14.0);
    float hole   = e.Param(1, 22.0) * 0.01;
    float sheen  = e.Param(2, 50.0) * 0.01;

    float4 src = e.Sample(e.uv);
    float2 grid = max(e.resolution / max(beadPx, 4.0), float2(4.0, 4.0));
    float2 cellUv = (floor(e.uv * grid) + 0.5) / grid;
    float2 local = frac(e.uv * grid) - 0.5;

    float3 beadCol = e.Sample(cellUv).rgb;
    float d = length(local);
    float outer = smoothstep(0.49, 0.43, d);
    float inner = smoothstep(hole * 0.55, hole * 0.85, d);
    float rim   = outer * inner;

    float spec = smoothstep(0.22, 0.02, length(local - float2(-0.14, -0.14))) * sheen * rim;
    float3 col = beadCol * rim * (0.85 + 0.3 * (0.5 - local.y)) + spec * 0.65;

    return float4(lerp(src.rgb, saturate(col), e.master), src.a);
}
