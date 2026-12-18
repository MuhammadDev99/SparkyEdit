// Betamax Tape Tracking: head-switching noise bar & horizontal tracking wave.
// sparky:frame
float4 Effect(EffectInput e)
{
    float inten = saturate(e.values.x / 100.0);
    float spd = e.values.y / 100.0;
    float noise = saturate(e.values.z / 100.0);

    float barPos = frac(e.time * spd * 0.35);
    float dist = abs(e.uv.y - barPos);
    float inBar = exp(-dist * 18.0);
    float tear = (SpPerlin(float2(e.uv.y * 45.0, e.time * 18.0 * spd)) - 0.5) * 0.08 * inBar * inten;
    float3 col = Fetch(saturate(e.uv + float2(tear, 0.0))).rgb;
    float staticN = SpIgn(SpUvToPixel(e.uv, e.aspect, 1080.0) + floor(e.time * 30.0) * 17.0);
    col = lerp(col, staticN.xxx, inBar * noise * inten * 0.65);
    return float4(col, e.color.a);
}
