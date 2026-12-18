// Liquid Mercury: undulating molten silver with studio environment reflections.
// values : xyzw Tint
// values2: x Relief (%)   y Ripple (%)   z Speed (%)   w Shine (%)
// values3: x Color Keep (%)   y Mix (%)
// sparky:frame

float4 Effect(EffectInput e)
{
    float relief = (e.values2.x / 100.0) * 4.5;
    float ripple = saturate(e.values2.y / 100.0) * 0.35;
    float spd    = e.values2.z / 100.0;
    float shine  = e.values2.w / 100.0;
    float cKeep  = saturate(e.values3.x / 100.0);
    float mixAmt = saturate(e.values3.y / 100.0);

    float2 px = float2(1.0 / (1280.0 * max(e.aspect, 0.1)), 1.0 / 720.0) * 2.5;
    float  hC = SpLuma(e.color.rgb);
    float  hR = SpLuma(Fetch(saturate(e.uv + float2(px.x, 0.0))).rgb);
    float  hD = SpLuma(Fetch(saturate(e.uv + float2(0.0, px.y))).rgb);

    float2 rip = SpCurl(e.uv * float2(e.aspect, 1.0) * 5.0, e.time * spd * 0.7) * ripple;
    float3 n = normalize(float3((hC - hR) * relief + rip.x, (hC - hD) * relief + rip.y, 0.42));

    // Synthetic studio environment reflection
    float3 refl = reflect(float3(0.0, 0.0, -1.0), n);
    float  band = 0.5 + 0.5 * sin(refl.y * 5.0 + refl.x * 2.5);
    float  spec = pow(saturate(dot(refl, normalize(float3(-0.4, -0.6, 0.7)))), 12.0) * shine;

    float3 chrome = e.values.rgb * (0.22 + 0.85 * pow(band, 1.4) * (0.4 + 0.7 * hC)) + spec;
    chrome = lerp(chrome, chrome * lerp(float3(1.0, 1.0, 1.0), e.color.rgb * 1.4, cKeep), cKeep);

    return float4(lerp(e.color.rgb, saturate(chrome), mixAmt), e.color.a);
}
