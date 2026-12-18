// Byzantine Tile Mosaic: square ceramic tesserae with grout & slight tilt.
// sparky:frame
float4 Effect(EffectInput e)
{
    float count = max(e.values2.x, 4.0);
    float grout = saturate(e.values2.y / 100.0) * 0.25;
    float tilt = saturate(e.values2.z / 100.0);
    float mixA = saturate(e.values2.w / 100.0);

    float2 p = float2(e.uv.x * e.aspect, e.uv.y) * count;
    float2 cell = floor(p);
    float2 f = frac(p) - 0.5;
    float2 rnd = SpHash22(cell) - 0.5;
    float2 rf = SpRotate(f, rnd.x * 0.35 * tilt);

    float2 suv = saturate(float2((cell + 0.5) / float2(count * max(e.aspect, 0.1), count)));
    float3 tile = Fetch(suv).rgb * (1.0 + rnd.y * 0.15 * tilt);
    float d = max(abs(rf.x), abs(rf.y));
    float border = smoothstep(0.46 - grout, 0.49 - grout * 0.3, d);
    float3 outRgb = lerp(saturate(tile), e.values.rgb, border);
    return float4(lerp(e.color.rgb, outRgb, mixA), e.color.a);
}
