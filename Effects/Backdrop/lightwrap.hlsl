// Light Wrap: the blurred picture UNDER the layer is added just inside the layer's edge, so a cut-out subject picks up the light of its background. The edge is found from the alpha: a pixel that is
// opaque while the ring around it is partly transparent is on the rim; the wrap fades toward the inside.
// values : x Width (% of the picture height: the ring radius)   y Intensity (%)   z Softness (% of the canvas height: how blurred the borrowed light is)   w Saturation (%)
// sparky:backdrop
// sparky:backdrop-reach 14
// The effect reads the alpha around the pixel (Fetch with offsets), so it is a pass head. Without a backdrop the layer is returned unchanged; fully opaque pictures (no edge) are unchanged too.

float4 Effect(EffectInput e)
{
    if (HasBackdrop() < 0.5)
        return e.color;

    float  w     = max(e.values.x / 100.0, 0.002);
    float  amt   = e.values.y / 100.0;
    float  soft  = e.values.z / 100.0;
    float  sat   = e.values.w / 100.0;

    float2 r   = float2(w / max(e.aspect, 0.1), w);
    float  sum = 0.0;
    [unroll] for (int i = 0; i < 8; i++)
    {
        float  ang = 6.2831853 * ((float)i + 0.5) / 8.0;
        sum += Fetch(e.uv + float2(cos(ang), sin(ang)) * r).a;
    }
    float inner = e.color.a * saturate(1.0 - sum / 8.0);   // 1 on the rim of a subject, 0 deep inside and outside it
    inner = inner * inner * (3.0 - 2.0 * inner);

    float3 wrap = FetchBackdropBlur(e.uv, soft).rgb;
    wrap = lerp(SpLuma(wrap).xxx, wrap, sat);
    float3 rgb = e.color.rgb + wrap * (inner * amt);
    return float4(saturate(rgb), e.color.a);
}
