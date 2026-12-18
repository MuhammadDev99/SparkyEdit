// sparky:pointwise
// Ilford silver-gelatin monochrome
float4 Effect(EffectInput e)
{
    float contrast = e.Param(0, 45.0) * 0.01;
    float redFilter = e.Param(1, 30.0) * 0.01;
    float silver   = e.Param(2, 15.0) * 0.01;

    float4 src = e.Sample(e.uv);
    float3 weights = lerp(float3(0.299, 0.587, 0.114), float3(0.55, 0.38, 0.07), redFilter);
    float bw = dot(src.rgb, weights);

    bw = lerp(bw, smoothstep(0.03, 0.97, bw), contrast * 0.85);
    float3 col = float3(bw, bw, bw) * lerp(float3(1.0, 1.0, 1.0), float3(0.98, 0.99, 1.03), silver);

    return float4(lerp(src.rgb, saturate(col), e.master), src.a);
}
