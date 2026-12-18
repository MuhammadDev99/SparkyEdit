// Anamorphic Oval Bokeh: 2x stretched elliptical bokeh in linear HDR.
// sparky:multipass
// sparky:linear
float4 Bokeh(EffectInput e)
{
    float2 px = PassTexel() * clamp(e.values.x, 1.0, 35.0) * 0.5;
    float squeeze = max(e.values.y, 1.0);
    float hiB = e.values.z / 100.0;
    float3 sum = float3(0.0, 0.0, 0.0);
    float wSum = 0.0;
    const float golden = 2.3999632;
    [unroll] for (int i = 0; i < 16; i++)
    {
        float r = sqrt(((float)i + 0.5) / 16.0);
        float a = (float)i * golden;
        float2 dir = float2(cos(a) / squeeze, sin(a) * squeeze * 0.65) * r;
        float3 c = SpSrgbToLinear(max(Fetch(saturate(e.uv + dir * px)).rgb, 0.0));
        float w = 1.0 + pow(saturate(SpLuma(c)), 3.0) * hiB * 6.0;
        sum += c * w;
        wSum += w;
    }
    return float4(sum / max(wSum, 1e-4), 1.0);
}
float4 Final(EffectInput e)
{
    float mixA = saturate(e.values.w / 100.0);
    float3 sharp = SpSrgbToLinear(max(e.color.rgb, 0.0));
    float3 blur = FetchPass(SPARKY_PASS_BOKEH, e.uv).rgb;
    float3 outLin = SpTonemapAgx(max(lerp(sharp, blur, mixA), 0.0) * 1.15);
    float3 rgb = SpDither8(SpLinearToSrgb(saturate(outLin)), SpUvToPixel(e.uv, e.aspect, 1080.0));
    return float4(rgb, e.color.a);
}
