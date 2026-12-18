// sparky:linear
// Pyrography woodgrain pyro-relief
float4 Effect(EffectInput e)
{
    float grainScale = e.Param(0, 22.0);
    float burnDepth  = e.Param(1, 75.0) * 0.01;
    float keepColor  = e.Param(2, 25.0) * 0.01;

    float4 src = e.Sample(e.uv);
    float luma = dot(src.rgb, float3(0.299, 0.587, 0.114));

    float2 p = e.uv * float2(grainScale * 0.35, grainScale);
    float warp = sin(p.x * 2.5 + sin(p.y * 0.8) * 1.6);
    float ring = frac(p.y + warp * 0.45);
    float woodPattern = smoothstep(0.0, 0.25, ring) * smoothstep(1.0, 0.65, ring);

    float3 lightWood = float3(0.84, 0.66, 0.44);
    float3 darkWood  = float3(0.36, 0.21, 0.10);
    float3 timber = lerp(darkWood, lightWood, 0.35 + woodPattern * 0.65);

    float3 burned = timber * lerp(0.18, 1.12, pow(saturate(luma), 1.0 + burnDepth * 0.6));
    float3 col = lerp(burned, burned * (src.rgb + 0.35), keepColor);

    return float4(lerp(src.rgb, saturate(col), e.master), src.a);
}
