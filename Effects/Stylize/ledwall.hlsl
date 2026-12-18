// LED Jumbotron Wall: circular LED diodes in a dark matte housing grid.
// values : x Grid Size   y Dot Size (%)   z Brightness (%)   w Glow (%)
// values2: x Dead Pixels (%)   y Mix (%)
// sparky:frame

float4 Effect(EffectInput e)
{
    float scale  = max(e.values.x, 8.0);
    float rad    = clamp(e.values.y / 100.0, 0.15, 0.95) * 0.5;
    float bright = e.values.z / 100.0;
    float glow   = e.values.w / 100.0;
    float dead   = saturate(e.values2.x / 100.0) * 0.08;
    float mixAmt = saturate(e.values2.y / 100.0);

    float2 p    = float2(e.uv.x * e.aspect, e.uv.y) * scale;
    float2 cell = floor(p);
    float2 f    = frac(p) - 0.5;

    float2 sampleUv = saturate(float2((cell + 0.5) / float2(scale * max(e.aspect, 0.1), scale)));
    float3 ledCol = Fetch(sampleUv).rgb * bright;

    // Occasional dead diode
    float rnd = SpHash12(cell);
    float alive = step(dead, rnd);
    ledCol *= alive;

    float d = length(f);
    float core = 1.0 - smoothstep(rad * 0.72, rad, d);
    float halo = exp(-d * 4.5) * glow * 0.45;
    float3 housing = float3(0.03, 0.03, 0.04);

    float3 outRgb = housing + ledCol * (core + halo);
    return float4(lerp(e.color.rgb, saturate(outRgb), mixAmt), e.color.a);
}
