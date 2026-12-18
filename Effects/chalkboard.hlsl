// sparky:linear
// Dusty chalk outlines on slate chalkboard
float HashChalk(float2 p)
{
    p = frac(p * float2(127.1, 311.7));
    p += dot(p, p + 34.5);
    return frac(p.x * p.y);
}

float4 Effect(EffectInput e)
{
    float chalkGain = e.Param(0, 150.0) * 0.01;
    float dust      = e.Param(1, 35.0) * 0.01;
    float keepTint  = e.Param(2, 40.0) * 0.01;
    float3 boardCol = e.ParamColor(4, float3(0.08, 0.13, 0.11)).rgb;

    float4 src = e.Sample(e.uv);
    float2 px = e.texelSize * 1.6;
    float lL = dot(e.Sample(e.uv - float2(px.x, 0.0)).rgb, float3(0.299, 0.587, 0.114));
    float lR = dot(e.Sample(e.uv + float2(px.x, 0.0)).rgb, float3(0.299, 0.587, 0.114));
    float lU = dot(e.Sample(e.uv - float2(0.0, px.y)).rgb, float3(0.299, 0.587, 0.114));
    float lD = dot(e.Sample(e.uv + float2(0.0, px.y)).rgb, float3(0.299, 0.587, 0.114));

    float edge = saturate(length(float2(lR - lL, lD - lU)) * 3.8 * chalkGain);
    float grain = HashChalk(floor(e.uv * e.resolution * 0.5));
    float chalk = saturate(edge * (0.65 + grain * 0.65));

    float3 chalkTint = lerp(float3(0.95, 0.96, 0.92), normalize(src.rgb + 0.1) * 1.15, keepTint);
    float3 bg = boardCol + (grain - 0.5) * 0.05 * dust;
    float3 col = lerp(bg, chalkTint, chalk);

    return float4(lerp(src.rgb, saturate(col), e.master), src.a);
}
