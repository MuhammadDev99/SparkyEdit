// Vintage Super-8 Film Gate: rounded gate, sprocket hole, Kodachrome warmth, weave.
// values : x Gate Border (%)   y Sprocket (0/1)   z Warmth (%)   w Weave (%)
// values2: x Grain (%)         y Dust (%)         z Speed (%)    w Mix (%)
// sparky:frame

float4 Effect(EffectInput e)
{
    float border = saturate(e.values.x / 100.0);
    float sprock = e.values.y;
    float warmth = saturate(e.values.z / 100.0);
    float weave  = saturate(e.values.w / 100.0);
    float grain  = saturate(e.values2.x / 100.0);
    float dust   = saturate(e.values2.y / 100.0);
    float spd    = e.values2.z / 100.0;
    float mixAmt = saturate(e.values2.w / 100.0);

    float ft = floor(e.time * 18.0 * spd);
    float2 jitter = (SpHash22(float2(ft, 5.1)) - 0.5) * 0.008 * weave;
    float2 uv = saturate(e.uv + jitter);

    float3 col = Fetch(uv).rgb;
    // Kodachrome warm midtones & slightly faded shadows
    float3 koda = float3(col.r * 1.08 + 0.03, col.g * 1.01 + 0.02, col.b * 0.85 + 0.01);
    col = lerp(col, saturate(koda), warmth);

    float g = (SpIgn(SpUvToPixel(uv, e.aspect, 1080.0) + ft * 19.0) - 0.5) * 0.14 * grain;
    col = saturate(col + g);

    // Dust specks
    float2 dp = uv * float2(24.0 * e.aspect, 24.0);
    float  dh = SpHash12(floor(dp) + ft * 3.7);
    float  dMask = step(1.0 - 0.03 * dust, dh) * (1.0 - smoothstep(0.04, 0.14, length(frac(dp) - 0.5)));
    col *= (1.0 - dMask * 0.75);

    // Rounded film gate mask + left sprocket hole peek
    float  gateD = SpSdRoundBox(e.uv - 0.5, float2(0.455, 0.455), 0.045);
    float  gateM = 1.0 - smoothstep(0.0, 0.012, gateD);
    col *= lerp(1.0, gateM, border);

    if (sprock > 0.5 && border > 0.1)
    {
        float spD = SpSdRoundBox(float2(e.uv.x - 0.028, frac(e.uv.y * 2.0) - 0.5), float2(0.016, 0.12), 0.008);
        float spM = 1.0 - smoothstep(0.0, 0.005, spD);
        col = lerp(col, float3(0.95, 0.88, 0.75), spM * border * 0.85);
    }

    return float4(lerp(e.color.rgb, col, mixAmt), e.color.a);
}
