// Stamped Wax Relief: sculptural bas-relief embossing with directional rim light.
// sparky:frame
float4 Effect(EffectInput e)
{
    float depth = (e.values2.x / 100.0) * 4.5;
    float ang = radians(e.values2.y);
    float mixA = saturate(e.values2.z / 100.0);

    float2 px = float2(1.0 / (1280.0 * max(e.aspect, 0.1)), 1.0 / 720.0) * 2.2;
    float hC = SpLuma(e.color.rgb);
    float hR = SpLuma(Fetch(saturate(e.uv + float2(px.x, 0.0))).rgb);
    float hD = SpLuma(Fetch(saturate(e.uv + float2(0.0, px.y))).rgb);

    float3 n = normalize(float3((hC - hR) * depth, (hC - hD) * depth, 0.45));
    float3 l = normalize(float3(cos(ang) * 0.7, sin(ang) * 0.7, 0.7));
    float diff = saturate(dot(n, l));
    float spec = pow(saturate(dot(reflect(-l, n), float3(0.0, 0.0, 1.0))), 12.0) * 0.45;
    float3 outRgb = saturate(e.values.rgb * (0.35 + 0.95 * diff) + spec);
    return float4(lerp(e.color.rgb, outRgb, mixA), e.color.a);
}
