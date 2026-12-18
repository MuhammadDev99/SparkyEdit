// sparky:linear
// Spectral dispersion along detected luminance edges
float4 Effect(EffectInput e)
{
    float strength = e.Param(0, 70.0) * 0.01;
    float spread   = e.Param(1, 8.0);
    float thresh   = e.Param(2, 18.0) * 0.01;
    float angleDeg = e.Param(3, 25.0);

    float4 src = e.Sample(e.uv);
    float2 px = e.texelSize * 1.5;
    float lL = dot(e.Sample(e.uv - float2(px.x, 0.0)).rgb, float3(0.299, 0.587, 0.114));
    float lR = dot(e.Sample(e.uv + float2(px.x, 0.0)).rgb, float3(0.299, 0.587, 0.114));
    float lU = dot(e.Sample(e.uv - float2(0.0, px.y)).rgb, float3(0.299, 0.587, 0.114));
    float lD = dot(e.Sample(e.uv + float2(0.0, px.y)).rgb, float3(0.299, 0.587, 0.114));
    float edge = smoothstep(thresh, thresh + 0.35, length(float2(lR - lL, lD - lU)) * 2.5);

    float rad = radians(angleDeg);
    float2 disp = float2(cos(rad), sin(rad)) * e.texelSize * spread;

    float r = e.Sample(e.uv + disp * 1.2).r;
    float g = e.Sample(e.uv).g;
    float b = e.Sample(e.uv - disp * 1.2).b;
    float3 prism = float3(r, g, b);

    float3 rainbow = 0.5 + 0.5 * cos(6.28318 * (edge * 0.8 + float3(0.0, 0.33, 0.67)));
    float3 col = lerp(src.rgb, prism + rainbow * edge * 0.35, edge * strength);

    return float4(lerp(src.rgb, saturate(col), e.master), src.a);
}
