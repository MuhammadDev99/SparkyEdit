// Depth Z-Slice: isolates a depth band into alpha for text-behind-subject and layered compositing.
// sparky:depth
// sparky:cuts
// sparky:pointwise
//
// values : xyzw Glow Color (rgb + unused a)
// values2: x Near (%)   y Far (%)   z Feather (%)   w Edge Glow (%)
// values3: x Invert (0/1)   y Show Matte (0/1)

float4 Effect(EffectInput e)
{
    if (HasDepth() < 0.5)
        return e.color;

    float d = FetchDepth(e.uv); // 0 = near .. 1 = far
    float nearD = e.values2.x / 100.0;
    float farD  = max(e.values2.y / 100.0, nearD + 0.005);
    float feath = max(e.values2.z / 100.0, 0.002);

    float inNear = smoothstep(nearD - feath, nearD + feath, d);
    float inFar  = 1.0 - smoothstep(farD - feath, farD + feath, d);
    float mask   = saturate(inNear * inFar);

    if (e.values3.x > 0.5)
        mask = 1.0 - mask;

    if (e.values3.y > 0.5)
        return float4(mask.xxx, e.color.a);

    float edgeBand = saturate(4.0 * mask * (1.0 - mask));
    float glowAmt  = saturate(e.values2.w / 100.0) * edgeBand;
    float3 rgb     = lerp(e.color.rgb, e.values.rgb, glowAmt * 0.85) + e.values.rgb * glowAmt * 0.45;

    return float4(saturate(rgb), e.color.a * mask);
}
