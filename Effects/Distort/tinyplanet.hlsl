// Tiny Planet Projection: stereographic polar globe wrap.
// sparky:frame
float4 Effect(EffectInput e)
{
    float zoom = max(e.values.x / 100.0, 0.1);
    float rot = radians(e.values.y + e.time * e.values.z);
    float mixA = saturate(e.values.w / 100.0);

    float2 p = SpRotate(SpCentered(e.uv, e.aspect), rot);
    float r = length(p) / zoom;
    float ang = atan2(p.y, p.x);
    float2 uv = float2(ang / 6.2831853 + 0.5, 1.0 - saturate(2.0 * atan(r) / 3.14159265));
    return float4(lerp(e.color.rgb, Fetch(saturate(uv)).rgb, mixA), e.color.a);
}
