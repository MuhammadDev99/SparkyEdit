// Hex Energy Forcefield: glowing hexagonal sci-fi shield + pulse wave.
// sparky:frame
// sparky:pointwise
float4 Effect(EffectInput e)
{
    float scale = max(e.values2.x, 3.0);
    float inten = e.values2.y / 100.0;
    float spd = e.values2.z / 100.0;

    float2 p = float2(e.uv.x * e.aspect, e.uv.y) * scale;
    float2 r = float2(1.0, 1.7320508);
    float2 h = r * 0.5;
    float2 a = float2(SpMod(p.x, r.x), SpMod(p.y, r.y)) - h;
    float2 b = float2(SpMod(p.x - h.x, r.x), SpMod(p.y - h.y, r.y)) - h;
    float2 gv = (dot(a, a) < dot(b, b)) ? a : b;
    float edgeDist = 0.5 - max(abs(gv.x), dot(abs(gv), normalize(r)));
    float hexLine = 1.0 - smoothstep(0.02, 0.08, edgeDist);
    float wave = 0.35 + 0.65 * pow(0.5 + 0.5 * sin(length(SpCentered(e.uv, e.aspect)) * 14.0 - e.time * spd * 4.0), 2.0);
    float3 rgb = SpBlendScreen(e.color.rgb, saturate(e.values.rgb * hexLine * wave * inten * e.color.a));
    return float4(rgb, e.color.a);
}
