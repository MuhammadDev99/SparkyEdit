// sparky:linear
// Technical cyanotype blueprint with grid
float4 Effect(EffectInput e)
{
    float edgeGain = e.Param(0, 140.0) * 0.01;
    float gridMix  = e.Param(1, 35.0) * 0.01;
    float gridSize = e.Param(2, 16.0);
    float3 bgCol   = e.ParamColor(4, float3(0.05, 0.22, 0.52)).rgb;

    float4 src = e.Sample(e.uv);
    float2 px = e.texelSize * 1.25;
    float lL = dot(e.Sample(e.uv - float2(px.x, 0.0)).rgb, float3(0.299, 0.587, 0.114));
    float lR = dot(e.Sample(e.uv + float2(px.x, 0.0)).rgb, float3(0.299, 0.587, 0.114));
    float lU = dot(e.Sample(e.uv - float2(0.0, px.y)).rgb, float3(0.299, 0.587, 0.114));
    float lD = dot(e.Sample(e.uv + float2(0.0, px.y)).rgb, float3(0.299, 0.587, 0.114));
    float edge = saturate(length(float2(lR - lL, lD - lU)) * 3.5 * edgeGain);

    float aspect = e.resolution.x / max(e.resolution.y, 1.0);
    float2 g = abs(frac(e.uv * float2(gridSize * aspect, gridSize) - 0.5) - 0.5);
    float gridLine = smoothstep(0.04, 0.005, min(g.x, g.y)) * gridMix;

    float luma = dot(src.rgb, float3(0.299, 0.587, 0.114));
    float3 col = bgCol * (0.75 + luma * 0.45);
    col = lerp(col, float3(0.65, 0.85, 1.0), gridLine * 0.6);
    col = lerp(col, float3(0.96, 0.99, 1.0), edge);

    return float4(lerp(src.rgb, saturate(col), e.master), src.a);
}
