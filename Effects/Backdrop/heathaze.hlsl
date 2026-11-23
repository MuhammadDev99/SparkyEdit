// Heat Haze: curl noise bends the picture UNDER the layer wherever the layer is opaque. The layer is an invisible heat source (a soft white Solid Color over an engine, a road, a fire).
// values : x Amount (% of the picture height at full noise; 1 = 1 %)   y Scale (ripples across the picture height)   z Speed (%)   w Rise (% : how fast the ripples climb)
// values2: x Detail (%)
// sparky:backdrop
// sparky:backdrop-reach 6
// Pointwise: only reads e.color and the backdrop. The result is the bent backdrop with the layer's own alpha: the bend fades out with the layer's alpha, so a feathered source gives soft haze.

float4 Effect(EffectInput e)
{
    if (HasBackdrop() < 0.5)
        return e.color;

    float amount = e.values.x / 100.0;
    float scale  = e.values.y;
    float speed  = e.values.z / 100.0;
    float rise   = e.values.w / 100.0;
    float detail = e.values2.x / 100.0;

    float2 p  = float2(e.uv.x * e.aspect, e.uv.y) * scale;
    p.y      += e.time * rise * 2.0;
    float2 d  = SpCurl(p, e.time * speed);
    d        += SpCurl(p * 2.7 + 11.3, e.time * speed * 1.7) * (0.5 * detail);
    d        *= amount * float2(1.0 / max(e.aspect, 0.1), 1.0);

    float3 c = FetchBackdrop(e.uv + d * e.color.a).rgb;
    return float4(c, e.color.a);
}
