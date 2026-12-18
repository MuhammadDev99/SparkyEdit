// Hexagon Mosaic: true hexagonal honeycomb grid with borders and 3D bevel.
// values : xyzw Border Color
// values2: x Cell Size   y Border Width (%)   z Bevel (%)   w Saturation (%)
// values3: x Mix (%)
// sparky:frame

float4 HexCoord(float2 p)
{
    float2 r = float2(1.0, 1.7320508);
    float2 h = r * 0.5;
    float2 a = SpMod(p.x, r.x) * float2(1.0, 0.0) + SpMod(p.y, r.y) * float2(0.0, 1.0) - h;
    float2 b = SpMod(p.x - h.x, r.x) * float2(1.0, 0.0) + SpMod(p.y - h.y, r.y) * float2(0.0, 1.0) - h;
    float2 gv = (dot(a, a) < dot(b, b)) ? a : b;
    float  edgeDist = 0.5 - max(abs(gv.x), dot(abs(gv), normalize(r)));
    float2 id = p - gv;
    return float4(gv.x, gv.y, edgeDist, 0.0) + float4(0.0, 0.0, 0.0, 0.0);
}

float4 Effect(EffectInput e)
{
    float scale  = max(e.values2.x, 4.0);
    float bWidth = saturate(e.values2.y / 100.0) * 0.45;
    float bevel  = saturate(e.values2.z / 100.0);
    float sat    = e.values2.w / 100.0;
    float mixAmt = saturate(e.values3.x / 100.0);

    float2 p = float2(e.uv.x * e.aspect, e.uv.y) * scale;
    float2 r = float2(1.0, 1.7320508);
    float2 h = r * 0.5;
    float2 a = float2(SpMod(p.x, r.x), SpMod(p.y, r.y)) - h;
    float2 b = float2(SpMod(p.x - h.x, r.x), SpMod(p.y - h.y, r.y)) - h;
    float2 gv = (dot(a, a) < dot(b, b)) ? a : b;
    float2 center = p - gv;

    float2 sampleUv = saturate(float2(center.x / (scale * max(e.aspect, 0.1)), center.y / scale));
    float3 hexCol = SpSaturation(Fetch(sampleUv).rgb, sat);

    float edgeDist = 0.5 - max(abs(gv.x), dot(abs(gv), normalize(r)));
    float lit = saturate(dot(normalize(gv + 1e-4), normalize(float2(-0.6, -0.7)))) * bevel * 0.35;
    hexCol = saturate(hexCol + lit);

    float border = 1.0 - smoothstep(bWidth * 0.5, bWidth + 0.03, edgeDist);
    float3 outRgb = lerp(hexCol, e.values.rgb, border);

    return float4(lerp(e.color.rgb, outRgb, mixAmt), e.color.a);
}
