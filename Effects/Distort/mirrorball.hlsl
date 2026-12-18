// Disco Mirror Ball: spinning faceted sphere with tile glints.
// sparky:frame
float4 Effect(EffectInput e)
{
    float tiles = max(e.values.x, 4.0);
    float spin = radians(e.time * e.values.y);
    float spark = e.values.z / 100.0;
    float mixA = saturate(e.values.w / 100.0);

    float2 p = SpCentered(e.uv, e.aspect);
    float r2 = dot(p, p);
    if (r2 > 0.20)
        return float4(lerp(e.color.rgb, e.color.rgb * 0.25, mixA), e.color.a);

    float z = sqrt(max(0.20 - r2, 1e-4));
    float lon = atan2(p.x, z) + spin;
    float lat = asin(clamp(p.y / 0.4472, -1.0, 1.0));
    float2 sp = float2(lon / 6.2831853 + 0.5, lat / 3.14159265 + 0.5) * tiles;
    float2 cell = floor(sp);
    float2 suv = saturate((cell + 0.5) / tiles);
    float3 col = Fetch(suv).rgb * (0.65 + 0.55 * z / 0.4472);
    float glint = pow(0.5 + 0.5 * sin(SpHash12(cell) * 20.0 + e.time * 4.0), 10.0) * spark;
    return float4(lerp(e.color.rgb, saturate(col + glint), mixA), e.color.a);
}
