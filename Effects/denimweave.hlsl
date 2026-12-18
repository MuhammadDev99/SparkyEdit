// sparky:linear
// Diagonal twill denim fabric weave
float4 Effect(EffectInput e)
{
    float scale    = e.Param(0, 120.0);
    float depth    = e.Param(1, 55.0) * 0.01;
    float indigo   = e.Param(2, 45.0) * 0.01;

    float4 src = e.Sample(e.uv);
    float2 p = e.uv * float2(scale * (e.resolution.x / max(e.resolution.y, 1.0)), scale);

    float warp = sin(p.x * 6.28318) * 0.5 + 0.5;
    float weft = sin((p.y + floor(p.x) * 0.35) * 6.28318) * 0.5 + 0.5;
    float twill = lerp(warp, weft, step(0.5, frac((p.x + p.y) * 0.25)));

    float luma = dot(src.rgb, float3(0.299, 0.587, 0.114));
    float3 denimTint = lerp(float3(0.10, 0.18, 0.36), float3(0.55, 0.72, 0.92), luma);
    float3 baseCol = lerp(src.rgb, denimTint, indigo);
    float3 col = baseCol * lerp(1.0, 0.72 + twill * 0.56, depth);

    return float4(lerp(src.rgb, saturate(col), e.master), src.a);
}
