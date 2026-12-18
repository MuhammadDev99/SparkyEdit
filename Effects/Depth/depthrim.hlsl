// Depth Rim Light: directional grazing silhouette backlight from depth normals & discontinuities.
// sparky:depth
// sparky:pointwise
//
// values : xyzw Rim Color
// values2: x Intensity (%)   y Angle (deg)   z Width (%)   w Max Depth (%)
// values3: x Relief (%)      y Softness (%)

float4 Effect(EffectInput e)
{
    if (HasDepth() < 0.5)
        return e.color;

    float d = FetchDepth(e.uv);
    float maxD = e.values2.w / 100.0;
    float soft = max(e.values3.y / 100.0, 0.04);
    float fgMask = 1.0 - smoothstep(maxD - soft * 0.25, maxD + soft * 0.25, d);

    float relief = (e.values3.x / 100.0) * 6.0;
    float3 n = DepthNormal(e.uv, relief);
    float ang = radians(e.values2.y);
    float2 light2 = float2(cos(ang), sin(ang));

    // Grazing Fresnel + directional side weighting
    float fresnel = pow(saturate(1.0 - abs(n.z)), lerp(3.5, 0.8, saturate(e.values2.z / 100.0)));
    float dirSide = saturate(dot(normalize(n.xy + 1e-4), light2) * 0.5 + 0.5);
    float rim = fresnel * lerp(0.25, 1.0, dirSide) * fgMask;

    float intensity = e.values2.x / 100.0;
    float3 rgb = saturate(e.color.rgb + e.values.rgb * rim * intensity * e.color.a);
    return float4(rgb, e.color.a);
}
