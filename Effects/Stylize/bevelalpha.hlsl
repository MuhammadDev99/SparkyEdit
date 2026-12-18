// Bevel Alpha: directional 3D bevel highlight & shadow shading on text and alpha edges.
//
// values  : x Thickness (% width)  y Light Angle (deg)  z Intensity (%)  w Softness (%)
// values2 : x Specular (%)

float4 Effect(EffectInput e)
{
    if (e.color.a < 0.001)
        return e.color;

    float thick = max(e.values.x / 100.0, 0.001) * 0.35;
    float soft  = 0.5 + saturate(e.values.w / 100.0) * 1.5;
    float2 o    = float2(thick, thick * e.aspect) * soft;

    float ax0 = Fetch(saturate(e.uv - float2(o.x, 0.0))).a;
    float ax1 = Fetch(saturate(e.uv + float2(o.x, 0.0))).a;
    float ay0 = Fetch(saturate(e.uv - float2(0.0, o.y))).a;
    float ay1 = Fetch(saturate(e.uv + float2(0.0, o.y))).a;

    float2 grad = float2(ax1 - ax0, ay1 - ay0);
    float  slope = length(grad);
    if (slope < 0.001)
        return e.color;

    float2 n = grad / slope;
    float  ang = radians(e.values.y);
    float2 ldir = float2(cos(ang), -sin(ang));
    float  ndotl = dot(n, ldir);

    float intensity = max(e.values.z / 100.0, 0.0);
    float specAmt   = saturate(e.values2.x / 100.0);
    float rim       = saturate(slope * 1.5);

    float light = max(ndotl, 0.0) * rim * intensity * 0.55;
    float dark  = max(-ndotl, 0.0) * rim * intensity * 0.55;
    float spec  = pow(max(ndotl, 0.0), 6.0) * rim * specAmt * intensity * 0.75;

    float3 rgb = saturate(e.color.rgb * (1.0 - dark) + (light + spec).xxx);
    return float4(rgb, e.color.a);
}
