// sparky:linear
// Bas-relief sculpted marble stone
float4 Effect(EffectInput e)
{
    float chisel   = e.Param(0, 140.0) * 0.01;
    float veins    = e.Param(1, 35.0) * 0.01;
    float angleDeg = e.Param(2, 45.0);

    float4 src = e.Sample(e.uv);
    float2 px = e.texelSize * 2.0;
    float lL = dot(e.Sample(e.uv - float2(px.x, 0.0)).rgb, float3(0.299, 0.587, 0.114));
    float lR = dot(e.Sample(e.uv + float2(px.x, 0.0)).rgb, float3(0.299, 0.587, 0.114));
    float lU = dot(e.Sample(e.uv - float2(0.0, px.y)).rgb, float3(0.299, 0.587, 0.114));
    float lD = dot(e.Sample(e.uv + float2(0.0, px.y)).rgb, float3(0.299, 0.587, 0.114));

    float3 n = normalize(float3((lL - lR) * 4.0 * chisel, (lU - lD) * 4.0 * chisel, 1.0));
    float rad = radians(angleDeg);
    float3 lightDir = normalize(float3(cos(rad), sin(rad), 0.75));
    float diff = saturate(dot(n, lightDir));

    float veinWave = sin(e.uv.x * 11.0 + e.uv.y * 7.0 + sin(e.uv.x * 23.0) * 1.3);
    float veinLine = smoothstep(0.88, 0.99, abs(veinWave)) * veins;

    float3 stone = lerp(float3(0.88, 0.87, 0.85), float3(0.48, 0.50, 0.54), veinLine);
    float3 col = stone * (0.35 + diff * 0.75);

    return float4(lerp(src.rgb, saturate(col), e.master), src.a);
}
