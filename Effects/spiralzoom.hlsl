// sparky:frame
// Twisting spiral vortex distortion
float4 Effect(EffectInput e)
{
    float2 center = e.ParamPoint(0, float2(0.5, 0.5));
    float twist   = e.Param(2, 2.4);
    float radius  = e.Param(3, 0.65);

    float4 src = e.Sample(e.uv);
    float aspect = e.resolution.x / max(e.resolution.y, 1.0);
    float2 d = (e.uv - center) * float2(aspect, 1.0);
    float dist = length(d);

    float falloff = smoothstep(radius, 0.0, dist);
    float ang = falloff * twist + sin(e.time * 1.2) * 0.25 * falloff;
    float s = sin(ang);
    float c = cos(ang);

    float2 rot = float2(d.x * c - d.y * s, d.x * s + d.y * c);
    float2 uv = rot / float2(aspect, 1.0) + center;

    float3 col = e.Sample(saturate(uv)).rgb;
    return float4(lerp(src.rgb, col, e.master), src.a);
}
