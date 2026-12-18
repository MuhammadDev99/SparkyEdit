// Kintsugi Gold Cracks: organic fault lines filled with shimmering metallic gold.
// values : xyzw Gold Color
// values2: x Crack Scale   y Crack Width (%)   z Shard Shift (%)   w Glint (%)
// values3: x Warp (%)      y Mix (%)
// sparky:frame

float4 Effect(EffectInput e)
{
    float scale  = max(e.values2.x, 1.5);
    float cWidth = lerp(0.015, 0.14, saturate(e.values2.y / 100.0));
    float shift  = (e.values2.z / 100.0) * 0.012;
    float glint  = e.values2.w / 100.0;
    float warp   = saturate(e.values3.x / 100.0) * 0.45;
    float mixAmt = saturate(e.values3.y / 100.0);

    float2 p = float2(e.uv.x * e.aspect, e.uv.y) * scale;
    float2 wp = SpDomainWarp(p, warp, 0.0);
    float3 vor = SpVoronoi(wp);
    float  edgeDist = vor.y - vor.x;
    float  cellId   = vor.z;

    float2 shardOff = (SpHash22(float2(cellId * 17.3, cellId * 31.7)) - 0.5) * shift;
    float3 shardCol = Fetch(saturate(e.uv + shardOff)).rgb;

    float crack = 1.0 - smoothstep(cWidth * 0.4, cWidth, edgeDist);
    float shine = 0.55 + 0.45 * sin(e.uv.x * 14.0 + e.uv.y * 10.0 - e.time * 2.5 + cellId * 6.0);
    float3 gold = e.values.rgb * (0.75 + 0.55 * shine * glint) + float3(1.0, 0.96, 0.8) * pow(shine, 5.0) * glint * 0.5;

    // Subtle dark seam border next to the gold
    float seam = (1.0 - smoothstep(cWidth, cWidth * 1.45, edgeDist)) * (1.0 - crack);
    shardCol *= (1.0 - seam * 0.45);

    float3 outRgb = lerp(shardCol, saturate(gold), crack);
    return float4(lerp(e.color.rgb, outRgb, mixAmt), e.color.a);
}
