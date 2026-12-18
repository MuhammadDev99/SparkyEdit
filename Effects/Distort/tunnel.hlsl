// 3D Hyper-Tunnel: cylindrical wormhole projection with forward flight and depth fog.
// values : xyzw Fog Color
// values2: x Speed (%)   y Twist (deg)   z Repeat   w Depth Fog (%)
// values3: x Zoom (%)    y Mix (%)
// sparky:frame

float4 Effect(EffectInput e)
{
    float speed  = e.values2.x / 100.0;
    float twist  = radians(e.values2.y);
    float rep    = max(floor(e.values2.z + 0.5), 1.0);
    float fogAmt = saturate(e.values2.w / 100.0);
    float zoom   = max(e.values3.x / 100.0, 0.1);
    float mixAmt = saturate(e.values3.y / 100.0);

    float2 p = SpCentered(e.uv, e.aspect);
    float  r = max(length(p), 0.002);
    float  ang = atan2(p.y, p.x);

    float  depth = (0.38 * zoom) / r;
    float  u = (ang / 6.2831853 + 0.5) * rep + depth * (twist / 6.2831853);
    float  v = depth + e.time * speed * 0.85;

    // Mirror-tile so seams vanish smoothly
    float2 tuv = abs(frac(float2(u, v) * 0.5) * 2.0 - 1.0);
    float3 wall = Fetch(saturate(tuv)).rgb;

    float fog = 1.0 - smoothstep(0.04, 0.35, r);
    wall = lerp(wall, e.values.rgb, fog * fogAmt);

    return float4(lerp(e.color.rgb, wall, mixAmt), e.color.a);
}
