// Door Peephole Fisheye: 180-deg hemispherical lens with circular mask and chroma.
// values : x Strength (%)   y Radius (%)   z Chroma (%)   w Glass Glint (%)
// values2: x Edge Soft (%)  y Zoom (%)
// sparky:frame

float4 Effect(EffectInput e)
{
    float str    = e.values.x / 100.0;
    float rad    = max(e.values.y / 100.0, 0.1);
    float chroma = saturate(e.values.z / 100.0) * 0.025;
    float glint  = saturate(e.values.w / 100.0);
    float soft   = max(e.values2.x / 100.0, 0.004);
    float zoom   = max(e.values2.y / 100.0, 0.25);

    float2 p = SpCentered(e.uv, e.aspect);
    float  r = length(p);
    float  rn = r / rad;

    float  mask = 1.0 - smoothstep(1.0 - soft, 1.0, rn);
    float  fish = pow(saturate(rn), 1.0 + str * 1.6) * rad / max(r, 1e-4) / zoom;
    float2 dir = (r > 1e-4) ? normalize(p) : float2(0.0, 0.0);

    float2 uvR = SpUncentered(p * fish + dir * chroma * rn, e.aspect);
    float2 uvG = SpUncentered(p * fish, e.aspect);
    float2 uvB = SpUncentered(p * fish - dir * chroma * rn, e.aspect);

    float3 col = float3(
        Fetch(saturate(uvR)).r,
        Fetch(saturate(uvG)).g,
        Fetch(saturate(uvB)).b
    );

    float dome = saturate(dot(normalize(float3(-p.x * 2.0, -p.y * 2.0, 0.85)), normalize(float3(0.5, 0.6, 0.65))));
    col += pow(dome, 14.0) * glint * 0.55;
    col *= mask;

    return float4(saturate(col), e.color.a);
}
