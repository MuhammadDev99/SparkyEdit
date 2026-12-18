// Sunlit Pool Caustics: dancing Voronoi water-refraction light ribbons.
// sparky:frame
// sparky:pointwise
float4 Effect(EffectInput e)
{
    float inten = e.values2.x / 100.0;
    float scale = e.values2.y;
    float spd = e.values2.z / 100.0;
    float t = e.time * spd * 0.45;
    float2 p = float2(e.uv.x * e.aspect, e.uv.y) * scale;
    float3 v1 = SpVoronoi(p + float2(t, -t * 0.6));
    float3 v2 = SpVoronoi(p * 1.35 + float2(-t * 0.7, t * 0.8));
    float c = pow(saturate(1.0 - (v1.y - v1.x) * 3.0), 3.0) * 0.6 + pow(saturate(1.0 - (v2.y - v2.x) * 3.0), 3.0) * 0.4;
    float3 rgb = SpBlendScreen(e.color.rgb, saturate(e.values.rgb * c * inten * e.color.a));
    return float4(rgb, e.color.a);
}
