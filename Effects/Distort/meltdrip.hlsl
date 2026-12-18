// Melting Paint Drip: organic downward liquid ooze with glossy edge sheen.
// values : x Amount (%)   y Drip Scale   z Speed (%)   w Sheen (%)
// values2: x Wave (%)     y Mix (%)
// sparky:frame

float4 Effect(EffectInput e)
{
    float amt    = (e.values.x / 100.0) * 0.28;
    float dScale = e.values.y;
    float spd    = e.values.z / 100.0;
    float sheen  = saturate(e.values.w / 100.0);
    float wave   = (e.values2.x / 100.0) * 0.015;
    float mixAmt = saturate(e.values2.y / 100.0);

    float t = e.time * spd * 0.45;
    float n1 = SpFbm(float2(e.uv.x * dScale, t * 0.35), 3);
    float n2 = SpPerlin(float2(e.uv.x * dScale * 2.2, e.uv.y * 3.0 - t));

    float drip = pow(saturate(n1), 1.4) * amt * (0.35 + 0.65 * e.uv.y);
    float xWav = n2 * wave;

    float2 sampleUv = saturate(float2(e.uv.x + xWav, e.uv.y - drip));
    float3 col = Fetch(sampleUv).rgb;

    float ridge = pow(saturate(abs(n2)), 4.0) * sheen * 0.45;
    col = saturate(col + ridge);

    return float4(lerp(e.color.rgb, col, mixAmt), e.color.a);
}
