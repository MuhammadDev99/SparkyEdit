// sparky:frame
// PAL broadcast CRT scanlines and chroma crawl
float4 Effect(EffectInput e)
{
    float scanAmt  = e.Param(0, 45.0) * 0.01;
    float chroma   = e.Param(1, 35.0) * 0.01;
    float lines    = e.Param(2, 288.0);

    float4 src = e.Sample(e.uv);
    float scan = 0.5 + 0.5 * sin(e.uv.y * lines * 6.28318);
    float crawl = sin(e.uv.y * 90.0 + e.time * 12.0) * e.texelSize.x * 2.5 * chroma;

    float r = e.Sample(saturate(e.uv + float2(crawl, 0.0))).r;
    float g = src.g;
    float b = e.Sample(saturate(e.uv - float2(crawl, 0.0))).b;

    float3 col = float3(r, g, b) * (1.0 - scanAmt * 0.45 * (1.0 - scan));
    return float4(lerp(src.rgb, saturate(col), e.master), src.a);
}
