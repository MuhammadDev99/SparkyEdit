// sparky:linear
// Hand-carved linocut block print
float4 Effect(EffectInput e)
{
    float thresh    = e.Param(0, 50.0) * 0.01;
    float gougeFreq = e.Param(1, 55.0);
    float angleDeg  = e.Param(2, 30.0);
    float3 inkCol   = e.ParamColor(4, float3(0.08, 0.07, 0.09)).rgb;
    float3 paperCol = e.ParamColor(8, float3(0.95, 0.91, 0.83)).rgb;

    float4 src = e.Sample(e.uv);
    float luma = dot(src.rgb, float3(0.299, 0.587, 0.114));

    float rad = radians(angleDeg);
    float2 p = e.uv * float2(e.resolution.x / max(e.resolution.y, 1.0), 1.0);
    float proj = p.x * cos(rad) + p.y * sin(rad);
    float gouge = sin(proj * gougeFreq * 3.14159 + sin(p.y * 18.0) * 1.4) * 0.5 + 0.5;

    float cut = smoothstep(thresh - 0.18, thresh + 0.18, luma + (gouge - 0.5) * 0.35);
    float3 col = lerp(inkCol, paperCol, cut);

    return float4(lerp(src.rgb, col, e.master), src.a);
}
