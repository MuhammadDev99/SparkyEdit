// 3D Sphere: analytic 3D sphere projection with Euler XYZ rotation & Blinn-Phong lighting.
// sparky:frame
//
// values  : x Radius (%)  y Rotation X (deg)  z Rotation Y (deg)  w Rotation Z (deg)
// values2 : xy Centre (uv)  z Light Intensity (%)  w Specular (%)

float4 Effect(EffectInput e)
{
    float rad    = max(e.values.x / 100.0, 0.02);
    float rx     = radians(e.values.y);
    float ry     = radians(e.values.z);
    float rz     = radians(e.values.w);
    float2 ctr   = e.values2.xy;
    float lightI = max(e.values2.z / 100.0, 0.0);
    float specI  = max(e.values2.w / 100.0, 0.0);

    float2 p = (e.uv - ctr) * float2(e.aspect, 1.0) / rad;
    float  r2 = dot(p, p);
    float  r  = sqrt(max(r2, 0.0));
    float  aa = 1.0 - smoothstep(0.985, 1.005, r);
    if (aa < 0.001)
        return float4(0.0, 0.0, 0.0, 0.0);

    float  z = sqrt(max(1.0 - r2, 0.0));
    float3 N = normalize(float3(p.x, -p.y, z));

    // Rotate normal by -Z, -Y, -X for texture lookup
    float3 q = N;
    float cz = cos(-rz), sz = sin(-rz);
    q = float3(q.x * cz - q.y * sz, q.x * sz + q.y * cz, q.z);
    float cy = cos(-ry), sy = sin(-ry);
    q = float3(q.x * cy + q.z * sy, q.y, -q.x * sy + q.z * cy);
    float cx = cos(-rx), sx = sin(-rx);
    q = float3(q.x, q.y * cx - q.z * sx, q.y * sx + q.z * cx);

    float u = atan2(q.x, q.z) / 6.2831853 + 0.5;
    float v = 0.5 - asin(clamp(q.y, -1.0, 1.0)) / 3.14159265;

    float4 tex = Fetch(float2(frac(u), saturate(v)));

    float3 V    = float3(0.0, 0.0, 1.0);
    float3 L    = normalize(float3(-0.45, 0.55, 0.70));
    float3 H    = normalize(L + V);
    float  diff = saturate(dot(N, L));
    float  spec = pow(saturate(dot(N, H)), 32.0) * specI;
    float  rim  = pow(1.0 - saturate(N.z), 3.0) * 0.25 * lightI;

    float  shade = lerp(1.0, 0.22 + diff * 0.95, saturate(lightI));
    float3 rgb   = tex.rgb * shade + (spec + rim).xxx * 0.65;
    return float4(saturate(rgb), tex.a * aa);
}
