// Energy Outline: Saber-style glowing plasma/lightning core tracing alpha edges in linear HDR.
// sparky:multipass
// sparky:pad
// sparky:reach
//
// values  : x Glow Radius (%)  y Thickness (%)  z Intensity (%)  w Turbulence (%)
// values2 : x Speed (%)        y Hue (deg)      z Core Heat (%)  w/values3.x pad room (reserved)

// Pass 1: Detect alpha edge + modulate with animated ridged plasma
float4 Edge(EffectInput e)
{
    float thick = max(e.values.y / 100.0, 0.002) * 0.45;
    float2 o    = float2(thick, thick * e.aspect);
    float  c    = Fetch(e.uv).a;

    float minA = c, maxA = c;
    [unroll]
    for (int i = 0; i < 8; i++)
    {
        float ang = (float)i * 0.78539816;
        float a   = Fetch(e.uv + float2(cos(ang), sin(ang)) * o).a;
        minA = min(minA, a);
        maxA = max(maxA, a);
    }

    float edgeBand = saturate((maxA - minA) * 1.35);
    float turb = saturate(e.values.w / 100.0);
    float spd  = max(e.values2.x / 100.0, 0.0);
    float2 np  = SpCentered(e.uv, e.aspect) * 8.0 + float2(e.time * spd * 0.7, -e.time * spd * 0.45);
    float  plasma = lerp(1.0, 0.45 + 0.95 * SpRidged(np, 3), turb);

    float3 col  = SpSrgbToLinear(SpHsvToRgb(float3(frac(e.values2.y / 360.0), 0.9, 1.0)));
    float  heat = saturate(e.values2.z / 100.0);
    float3 core = lerp(col, float3(1.0, 0.98, 0.95), pow(edgeBand, 2.2) * heat);

    return float4(core * edgeBand * plasma, 1.0);
}

float4 Down(EffectInput e)
{
    float spread = clamp(e.values.x / 3.0, 0.15, 6.5);
    float2 o = 0.5 * PassTexel() * spread;
    float3 s = Fetch(e.uv).rgb * 4.0;
    s += Fetch(e.uv + float2(-o.x, -o.y)).rgb;
    s += Fetch(e.uv + float2( o.x, -o.y)).rgb;
    s += Fetch(e.uv + float2(-o.x,  o.y)).rgb;
    s += Fetch(e.uv + float2( o.x,  o.y)).rgb;
    return float4(s / 8.0, 1.0);
}

float4 Up(EffectInput e)
{
    float spread = clamp(e.values.x / 3.0, 0.15, 6.5);
    float2 o = PassTexel() * spread;
    float3 s = 0.0;
    s += Fetch(e.uv + float2(-2.0 * o.x, 0.0)).rgb;
    s += Fetch(e.uv + float2( 2.0 * o.x, 0.0)).rgb;
    s += Fetch(e.uv + float2(0.0, -2.0 * o.y)).rgb;
    s += Fetch(e.uv + float2(0.0,  2.0 * o.y)).rgb;
    s += Fetch(e.uv + float2(-o.x, -o.y)).rgb * 2.0;
    s += Fetch(e.uv + float2( o.x, -o.y)).rgb * 2.0;
    s += Fetch(e.uv + float2(-o.x,  o.y)).rgb * 2.0;
    s += Fetch(e.uv + float2( o.x,  o.y)).rgb * 2.0;
    return float4(s / 12.0 + FetchPass(SPARKY_PASS_DOWN1, e.uv).rgb, 1.0);
}

float4 Final(EffectInput e)
{
    float intensity = max(e.values.z / 100.0, 0.0);
    float3 eCore = FetchPass(SPARKY_PASS_EDGE, e.uv).rgb;
    float3 eGlow = FetchPass(SPARKY_PASS_UP1, e.uv).rgb;
    float3 energy = (eCore * 1.15 + eGlow * 0.95) * intensity;

    bool room = e.values2.w > 0.0 || e.values3.x > 0.0;
    if (room)
    {
        float2 puv = SparkyPassUv(e.uv);
        float edgeDist = min(min(puv.x, 1.0 - puv.x), min(puv.y, 1.0 - puv.y));
        energy *= smoothstep(0.0, 0.08, edgeDist);
    }

    float3 srcLin = SpSrgbToLinear(max(e.color.rgb, 0.0));
    float3 sumLin = srcLin + energy;
    const float kneeTop = 0.78;
    float3 overLit  = max(sumLin - kneeTop, 0.0);
    float3 overHalo = max(energy - kneeTop, 0.0);
    float3 litSrgb  = SpLinearToSrgb(min(sumLin, kneeTop) + (1.0 - kneeTop) * (1.0 - exp(-overLit / (1.0 - kneeTop))));
    float3 haloSrgb = SpLinearToSrgb(min(energy, kneeTop) + (1.0 - kneeTop) * (1.0 - exp(-overHalo / (1.0 - kneeTop))));

    float  a     = e.color.a;
    float  ga    = saturate(max(haloSrgb.r, max(haloSrgb.g, haloSrgb.b)));
    float3 light = haloSrgb / max(ga, 0.0001);
    float  outA  = a + ga * (1.0 - a);
    float3 rgb   = (litSrgb * a + light * ga * (1.0 - a)) / max(outA, 0.0001);
    rgb          = outA > 0.0001 ? SpDither8(rgb, SpUvToPixel(e.uv, e.aspect, 1080.0)) : e.color.rgb;
    return float4(rgb, outA);
}
