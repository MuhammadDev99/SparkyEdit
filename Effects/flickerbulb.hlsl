// sparky:frame
// Fluorescent and tungsten bulb voltage flicker
float HashFlick(float x)
{
    return frac(sin(x * 91.345) * 47453.5453);
}

float4 Effect(EffectInput e)
{
    float depth  = e.Param(0, 45.0) * 0.01;
    float rate   = e.Param(1, 16.0);
    float warmth = e.Param(2, 30.0) * 0.01;

    float4 src = e.Sample(e.uv);
    float tick = floor(e.time * rate);
    float n = HashFlick(tick);
    float dip = step(0.28, n) ? 1.0 : (0.45 + n * 1.5);
    float gain = lerp(1.0, dip, depth);

    float3 warmShift = lerp(float3(1.0, 1.0, 1.0), float3(1.06, 0.96, 0.85), (1.0 - gain) * warmth * 2.0);
    float3 col = src.rgb * gain * warmShift;

    return float4(lerp(src.rgb, saturate(col), e.master), src.a);
}
