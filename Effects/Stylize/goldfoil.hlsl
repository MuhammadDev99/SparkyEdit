// Metallic Gold Foil: embossed metallic surface with brushed specular sweep.
// values : xyzw Custom Tint
// values2: x Metal (0..3)   y Relief (%)   z Shine (%)   w Light Angle (deg)
// values3: x Sweep Speed (%)   y Contrast (%)   z Mix (%)
// sparky:frame

float4 Effect(EffectInput e)
{
    int   metal  = clamp((int)(e.values2.x + 0.5), 0, 3);
    float relief = (e.values2.y / 100.0) * 3.5;
    float shine  = e.values2.z / 100.0;
    float ang    = radians(e.values2.w + e.time * (e.values3.x / 100.0) * 60.0);
    float contr  = e.values3.y / 100.0;
    float mixAmt = saturate(e.values3.z / 100.0);

    float2 px = float2(1.0 / (1280.0 * max(e.aspect, 0.1)), 1.0 / 720.0) * 2.0;
    float lC = SpLuma(e.color.rgb);
    float lR = SpLuma(Fetch(saturate(e.uv + float2(px.x, 0.0))).rgb);
    float lD = SpLuma(Fetch(saturate(e.uv + float2(0.0, px.y))).rgb);

    float3 n = normalize(float3((lC - lR) * relief, (lC - lD) * relief, 0.35));
    float3 lightDir = normalize(float3(cos(ang) * 0.7, sin(ang) * 0.7, 0.75));

    float diff = saturate(dot(n, lightDir));
    float spec = pow(saturate(dot(reflect(-lightDir, n), float3(0.0, 0.0, 1.0))), 10.0) * shine;

    float3 foilBase = (metal == 0) ? float3(0.95, 0.76, 0.28) :
                      (metal == 1) ? float3(0.95, 0.62, 0.58) :
                      (metal == 2) ? float3(0.86, 0.90, 0.96) :
                                     e.values.rgb;

    float tone = saturate((lC - 0.5) * contr + 0.5);
    float brush = (SpPerlin(float2(e.uv.x * 180.0, e.uv.y * 16.0)) - 0.5) * 0.08;
    float3 foil = foilBase * (0.28 + 0.92 * tone * (0.55 + 0.65 * diff) + brush) + lerp(foilBase, float3(1.0, 1.0, 1.0), 0.55) * spec;

    return float4(lerp(e.color.rgb, saturate(foil), mixAmt), e.color.a);
}
