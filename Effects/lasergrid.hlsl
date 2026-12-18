// sparky:frame
// Glowing synthwave laser grid overlay
float4 Effect(EffectInput e)
{
    float density   = e.Param(0, 12.0);
    float intensity = e.Param(1, 80.0) * 0.01;
    float tiltDeg   = e.Param(2, 15.0);
    float scroll    = e.Param(3, 1.0);
    float3 gridCol  = e.ParamColor(4, float3(0.95, 0.15, 0.65)).rgb;

    float4 src = e.Sample(e.uv);
    float rad = radians(tiltDeg);
    float2 p = e.uv - 0.5;
    float2 rp = float2(p.x * cos(rad) - p.y * sin(rad), p.x * sin(rad) + p.y * cos(rad));

    float2 g = rp * density + float2(0.0, e.time * scroll * 1.5);
    float2 dist = abs(frac(g - 0.5) - 0.5);
    float lineX = smoothstep(0.06, 0.005, dist.x);
    float lineY = smoothstep(0.06, 0.005, dist.y);
    float grid = max(lineX, lineY);
    float node = lineX * lineY;

    float3 glow = gridCol * grid * intensity + float3(1.0, 0.92, 1.0) * node * intensity * 0.7;
    float3 col = src.rgb + glow;
    return float4(lerp(src.rgb, saturate(col), e.master), src.a);
}
