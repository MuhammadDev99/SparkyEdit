// Polaroid Instant Frame: SX-70 photo border, inner shadow, paper grain, vintage grade.
// values : xyzw Frame Color
// values2: x Border Size (%)   y Vintage Grade (%)   z Inner Shadow (%)   w Paper Grain (%)
// values3: x Tilt (deg)
// sparky:frame

float4 Effect(EffectInput e)
{
    float bSize  = clamp(e.values2.x / 100.0, 0.02, 0.32);
    float vint   = saturate(e.values2.y / 100.0);
    float inShad = saturate(e.values2.z / 100.0);
    float grain  = saturate(e.values2.w / 100.0);
    float tilt   = radians(e.values3.x);

    float2 p = SpRotate(SpCentered(e.uv, e.aspect), tilt);
    float2 uv = SpUncentered(p, e.aspect);

    float left   = bSize * 0.65;
    float right  = 1.0 - bSize * 0.65;
    float top    = bSize * 0.85;
    float bottom = 1.0 - bSize * 1.85;

    float2 innerUv = float2(
        (uv.x - left) / max(right - left, 0.05),
        (uv.y - top) / max(bottom - top, 0.05)
    );

    float inWindow = step(left, uv.x) * step(uv.x, right) * step(top, uv.y) * step(uv.y, bottom);

    float3 photo = Fetch(saturate(innerUv)).rgb;
    float3 warmV = float3(photo.r * 1.06 + 0.04, photo.g * 1.02 + 0.03, photo.b * 0.88 + 0.05);
    photo = lerp(photo, saturate(warmV), vint);

    float edgeD = min(min(uv.x - left, right - uv.x), min(uv.y - top, bottom - uv.y));
    float shadow = smoothstep(0.0, 0.025, edgeD);
    photo *= lerp(1.0, 0.6 + 0.4 * shadow, inShad);

    float tooth = (SpFbm(uv * float2(e.aspect, 1.0) * 55.0, 3) - 0.5) * 0.08 * grain;
    float3 paper = saturate(e.values.rgb + tooth);

    float3 outRgb = lerp(paper, photo, inWindow);
    return float4(outRgb, e.color.a);
}
