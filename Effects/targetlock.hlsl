// sparky:frame
// Tactical HUD targeting reticle overlay
float4 Effect(EffectInput e)
{
    float2 center   = e.ParamPoint(0, float2(0.5, 0.5));
    float radius    = e.Param(2, 0.24);
    float thickness = e.Param(3, 0.004);
    float3 hudCol   = e.ParamColor(4, float3(0.15, 0.95, 0.85)).rgb;

    float4 src = e.Sample(e.uv);
    float aspect = e.resolution.x / max(e.resolution.y, 1.0);
    float2 d = (e.uv - center) * float2(aspect, 1.0);
    float r = length(d);
    float ang = atan2(d.y, d.x);

    float ring1 = smoothstep(thickness, thickness * 0.3, abs(r - radius));
    float ticks = step(0.25, sin(ang * 8.0 + e.time * 1.4));
    float ring2 = smoothstep(thickness * 1.2, thickness * 0.3, abs(r - radius * 0.72)) * ticks;

    float crossX = smoothstep(thickness * 0.8, thickness * 0.2, abs(d.y)) * step(radius * 0.35, abs(d.x)) * step(abs(d.x), radius * 1.25);
    float crossY = smoothstep(thickness * 0.8, thickness * 0.2, abs(d.x)) * step(radius * 0.35, abs(d.y)) * step(abs(d.y), radius * 1.25);

    float hud = saturate(ring1 + ring2 + crossX + crossY);
    float3 col = lerp(src.rgb, hudCol, hud * 0.9) + hudCol * hud * 0.25;

    return float4(lerp(src.rgb, saturate(col), e.master), src.a);
}
