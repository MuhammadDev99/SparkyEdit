// Stage Spotlight Cone: volumetric theatrical spotlight beam.
// sparky:frame
// sparky:pointwise
float4 Effect(EffectInput e)
{
    float2 orig = (e.values2.xy - 0.5) * float2(e.aspect, 1.0);
    float2 targ = (e.values2.zw - 0.5) * float2(e.aspect, 1.0);
    float2 p = SpCentered(e.uv, e.aspect);
    float width = max(e.values3.x / 100.0, 0.05);
    float inten = e.values3.y / 100.0;
    float amb = saturate(e.values3.z / 100.0);

    float2 dir = normalize(targ - orig + 1e-4);
    float2 v = p - orig;
    float along = max(dot(v, dir), 0.0);
    float perp = length(v - dir * along);
    float coneR = along * width + 0.04;
    float beam = (1.0 - smoothstep(coneR * 0.45, coneR, perp)) * step(0.0, dot(v, dir)) * exp(-along * 0.65);

    float3 col = e.color.rgb * lerp(amb, 1.0, beam) + e.values.rgb * beam * inten * 0.45;
    return float4(saturate(col), e.color.a);
}
