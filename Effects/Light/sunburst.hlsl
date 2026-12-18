// Golden Sunburst: animated radial sun rays + warm optical wash from a movable point.
// values : xyzw Color
// values2: xy Source (0..1)   z Intensity (%)   w Rays
// values3: x Spread (%)       y Speed (%)       z Warm Wash (%)
// sparky:frame
// sparky:pointwise

float4 Effect(EffectInput e)
{
    float2 srcUv = e.values2.xy;
    float  inten = e.values2.z / 100.0;
    float  rays  = max(e.values2.w, 2.0);
    float  spr   = max(e.values3.x / 100.0, 0.1);
    float  spd   = e.values3.y / 100.0;
    float  wash  = saturate(e.values3.z / 100.0);

    float2 d = (e.uv - srcUv) * float2(e.aspect, 1.0);
    float  r = length(d);
    float  ang = atan2(d.y, d.x);

    float  t = e.time * spd * 0.7;
    float  beam1 = pow(0.5 + 0.5 * sin(ang * rays + t), 2.5);
    float  beam2 = pow(0.5 + 0.5 * sin(ang * (rays * 0.5 + 2.0) - t * 0.6), 3.0);
    float  rayPattern = saturate(beam1 * 0.65 + beam2 * 0.45);

    float  falloff = exp(-r / (0.65 * spr));
    float  core    = exp(-r * r * 14.0 / spr);
    float3 sunLight = e.values.rgb * (rayPattern * falloff * 0.7 + core * 0.85 + falloff * wash * 0.4) * inten;

    float3 rgb = SpBlendScreen(e.color.rgb, saturate(sunLight * e.color.a));
    rgb = SpDither8(rgb, SpUvToPixel(e.uv, e.aspect, 1080.0));
    return float4(rgb, e.color.a);
}
