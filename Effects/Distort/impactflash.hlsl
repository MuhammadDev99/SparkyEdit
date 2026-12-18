// Sapphire Impact Flash: rhythmic zoom punch + chromatic burst + flash.
// values : xyzw Flash Color
// values2: x Amount (%)   y Pulse Rate (Hz)   z Zoom Punch (%)   w Flash (%)
// values3: x Chroma (%)   y Twist (deg)
// sparky:frame

float4 Effect(EffectInput e)
{
    float amt    = e.values2.x / 100.0;
    float hz     = e.values2.y;
    float zoomP  = (e.values2.z / 100.0) * 0.22;
    float flashA = e.values2.w / 100.0;
    float chroma = saturate(e.values3.x / 100.0) * 0.025;
    float twist  = radians(e.values3.y);

    float env = (hz > 0.05) ? pow(1.0 - frac(e.time * hz), 3.0) : 1.0;
    float hit = amt * env;

    float2 p = SpRotate(SpCentered(e.uv, e.aspect), twist * hit);
    p *= (1.0 - zoomP * hit);
    float2 uv = SpUncentered(p, e.aspect);
    float2 dir = (e.uv - 0.5);

    float3 col = float3(
        Fetch(saturate(uv + dir * chroma * hit)).r,
        Fetch(saturate(uv)).g,
        Fetch(saturate(uv - dir * chroma * hit)).b
    );

    col = saturate(col + e.values.rgb * flashA * hit * 0.65);
    return float4(col, e.color.a);
}
