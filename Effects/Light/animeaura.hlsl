// Anime Power Aura: upward spiky energy flames around bright subjects.
// values : xyzw Aura Color
// values2: x Intensity (%)   y Flame Scale   z Speed (%)   w Threshold (%)
// values3: x Sparks (%)      y Heat Shimmer (%)
// sparky:frame

float4 Effect(EffectInput e)
{
    float inten  = e.values2.x / 100.0;
    float scale  = e.values2.y;
    float spd    = e.values2.z / 100.0;
    float thr    = e.values2.w / 100.0;
    float sparks = e.values3.x / 100.0;
    float shim   = (e.values3.y / 100.0) * 0.008;

    float t = e.time * spd;
    float2 p = float2(e.uv.x * e.aspect, e.uv.y);

    // Upward flowing spiky flames
    float2 fp = p * float2(scale, scale * 0.35) + float2(0.0, t * 2.2);
    float  flame = pow(SpRidged(fp, 3), 1.8);
    float3 src = Fetch(saturate(e.uv + float2(0.0, -flame * shim))).rgb;

    // Detect bright subject & nearby halo
    float luma = SpLuma(src);
    float nearL = max(
        SpLuma(Fetch(saturate(e.uv + float2(0.0, 0.04))).rgb),
        max(SpLuma(Fetch(saturate(e.uv + float2(0.03, 0.0))).rgb), SpLuma(Fetch(saturate(e.uv - float2(0.03, 0.0))).rgb))
    );
    float subjMask = smoothstep(thr * 0.5, thr + 0.3, max(luma, nearL));

    float3 aura = lerp(e.values.rgb, float3(1.0, 1.0, 0.9), flame * 0.5) * flame * subjMask * inten * 1.4;

    // Rising energy sparks
    float2 sp = p * 18.0 + float2(sin(p.y * 8.0 + t * 2.0) * 0.3, t * 3.5);
    float  sh = SpHash12(floor(sp));
    float  sMask = step(0.92, sh) * (1.0 - smoothstep(0.05, 0.22, length(frac(sp) - 0.5))) * subjMask;
    aura += float3(1.0, 0.95, 0.75) * sMask * sparks * 1.2;

    float3 rgb = SpBlendScreen(src, saturate(aura * e.color.a));
    return float4(rgb, e.color.a);
}
