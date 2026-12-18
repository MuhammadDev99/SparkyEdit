// Liquid Chrome Morph: bubbling molten metal metaball warp & chrome reflections.
// values : xyzw Metal Tint
// values2: x Blob Scale   y Warp (%)   z Chrome Mix (%)   w Speed (%)
// values3: x Shine (%)    y Mix (%)
// sparky:frame

float4 Effect(EffectInput e)
{
    float scale  = e.values2.x;
    float warp   = (e.values2.y / 100.0) * 0.04;
    float cMix   = saturate(e.values2.z / 100.0);
    float spd    = e.values2.w / 100.0;
    float shine  = e.values3.x / 100.0;
    float mixAmt = saturate(e.values3.y / 100.0);

    float  t = e.time * spd * 0.55;
    float2 p = float2(e.uv.x * e.aspect, e.uv.y) * scale;
    float2 n = SpCurl(p, t);
    float  h = SpFbm(p + n * 0.85, 3);
    float  blob = smoothstep(0.42, 0.58, h);

    float3 col = Fetch(saturate(e.uv + n * warp * blob)).rgb;
    float  spec = pow(saturate(dot(normalize(float3(n, 0.65)), normalize(float3(-0.5, -0.6, 0.7)))), 12.0) * shine;
    float3 chrome = e.values.rgb * (0.35 + 0.85 * SpLuma(col) + spec * 0.65);

    float3 outRgb = lerp(col, saturate(chrome), blob * cMix);
    return float4(lerp(e.color.rgb, outRgb, mixAmt), e.color.a);
}
