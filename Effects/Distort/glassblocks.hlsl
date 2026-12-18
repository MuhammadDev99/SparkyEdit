// Architectural Glass Blocks: concave pillow-lens refraction + grout + bevels.
// values : x Blocks   y Refraction (%)   z Dispersion (%)   w Grout Width (%)
// values2: x Specular (%)   y Mix (%)
// sparky:frame

float4 Effect(EffectInput e)
{
    float blocks = max(floor(e.values.x + 0.5), 2.0);
    float refr   = (e.values.y / 100.0) * 0.04;
    float disp   = saturate(e.values.z / 100.0) * 0.35;
    float grout  = saturate(e.values.w / 100.0) * 0.25;
    float specA  = e.values2.x / 100.0;
    float mixAmt = saturate(e.values2.y / 100.0);

    float2 grid = float2(blocks * max(e.aspect, 0.1), blocks);
    float2 f    = frac(e.uv * grid) * 2.0 - 1.0;

    float2 n   = f * (1.0 - 0.35 * dot(f, f));
    float2 off = n * refr * float2(1.0 / max(e.aspect, 0.1), 1.0);

    float3 col = float3(
        Fetch(saturate(e.uv + off * (1.0 + disp))).r,
        Fetch(saturate(e.uv + off)).g,
        Fetch(saturate(e.uv + off * (1.0 - disp))).b
    );

    float edge = max(abs(f.x), abs(f.y));
    float spec = pow(saturate(dot(normalize(float3(-n, 0.7)), normalize(float3(0.5, 0.6, 0.6)))), 10.0) * specA * 0.45;
    float mortar = smoothstep(1.0 - grout - 0.03, 1.0 - grout, edge);

    col = lerp(saturate(col + spec), float3(0.18, 0.20, 0.22), mortar * 0.85);
    return float4(lerp(e.color.rgb, col, mixAmt), e.color.a);
}
