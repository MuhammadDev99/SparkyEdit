// Volumetric Moonbeams: silvery diagonal shafts of moonlight + drifting mist.
// sparky:frame
// sparky:pointwise
float4 Effect(EffectInput e)
{
    float inten = e.values2.x / 100.0;
    float ang = radians(e.values2.y);
    float spd = e.values2.z / 100.0;
    float mistA = saturate(e.values2.w / 100.0);

    float2 p = SpRotate(SpCentered(e.uv, e.aspect), ang);
    float t = e.time * spd * 0.35;
    float shafts = pow(SpFbm(float2(p.x * 6.0 + t * 0.4, 1.3), 3), 1.6);
    float mist = SpFbm(float2(p.x * 2.5 - t, p.y * 2.0 + t * 0.5), 3) * mistA;
    float topFade = 1.0 - smoothstep(0.0, 0.95, e.uv.y);

    float3 light = e.values.rgb * (shafts * topFade + mist * 0.45) * inten;
    float3 rgb = SpBlendScreen(e.color.rgb, saturate(light * e.color.a));
    return float4(rgb, e.color.a);
}
