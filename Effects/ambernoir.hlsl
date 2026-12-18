// sparky:pointwise
// Amber Noir high-drama grade
float4 Effect(EffectInput e)
{
    float crush    = e.Param(0, 40.0) * 0.01;
    float amberAmt = e.Param(1, 75.0) * 0.01;
    float keepColor = e.Param(2, 20.0) * 0.01;

    float4 src = e.Sample(e.uv);
    float luma = dot(src.rgb, float3(0.299, 0.587, 0.114));
    float curved = pow(saturate(luma), 1.0 + crush * 0.8);

    float3 darkCol = float3(0.03, 0.04, 0.06);
    float3 midCol  = float3(0.45, 0.25, 0.09);
    float3 hiCol   = float3(1.0, 0.78, 0.38);

    float3 noir = lerp(darkCol, midCol, smoothstep(0.0, 0.55, curved));
    noir = lerp(noir, hiCol, smoothstep(0.5, 1.0, curved));
    noir = lerp(float3(curved, curved, curved), noir, amberAmt);

    float3 col = lerp(noir, src.rgb, keepColor * 0.5);
    return float4(lerp(src.rgb, saturate(col), e.master), src.a);
}
