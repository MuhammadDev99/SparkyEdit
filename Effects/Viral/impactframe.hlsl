// Manga Impact Frame: high-contrast B&W anime ink + edge accent + polar radial speed lines + invert flash.
// values  : x Ink Contrast (%)  y Threshold (%)  z Speed Lines (%)  w Line Speed
// values2 : x Invert Flash (%)  y Line Density (%)

float4 Effect(EffectInput e)
{
    float inkContrast = saturate(e.values.x / 100.0);
    float th          = clamp(e.values.y / 100.0, 0.1, 0.9);
    float lineAmt     = saturate(e.values.z / 100.0);
    float lineSpeed   = max(e.values.w, 0.0);
    float invFlash    = saturate(e.values2.x / 100.0);
    float density     = clamp(e.values2.y / 100.0, 0.1, 1.0);

    float  d  = 1.5 / 1080.0;
    float2 ox = float2(d / max(e.aspect, 0.001), d);

    float cL = SpLuma(e.color.rgb);
    float gx = SpLuma(Fetch(saturate(e.uv + float2( ox.x, 0.0))).rgb)
             - SpLuma(Fetch(saturate(e.uv + float2(-ox.x, 0.0))).rgb);
    float gy = SpLuma(Fetch(saturate(e.uv + float2(0.0,  ox.y))).rgb)
             - SpLuma(Fetch(saturate(e.uv + float2(0.0, -ox.y))).rgb);
    float edge = length(float2(gx, gy));

    // High-contrast ink thresholding
    float spread = lerp(0.32, 0.04, inkContrast);
    float ink = smoothstep(th - spread, th + spread, cL - edge * 0.85);
    ink = saturate(ink - smoothstep(0.10, 0.28, edge) * inkContrast);

    // Dynamic polar radial speed lines converging on center
    if (lineAmt > 0.001)
    {
        float2 p = (e.uv - 0.5) * float2(e.aspect, 1.0);
        float  rad = length(p);
        float  ang = atan2(p.y, p.x);

        float tStep = floor(e.time * lineSpeed);
        float sectors = lerp(24.0, 120.0, density);
        float rayId = floor((ang / 6.2831853 + 0.5) * sectors);
        float n1 = SpHash12(float2(rayId, tStep));
        float n2 = SpHash12(float2(rayId * 1.7, tStep + 13.0));

        float rayMask = smoothstep(0.84 - density * 0.12, 0.96, n1);
        float radMask = smoothstep(0.16 + n2 * 0.20, 0.58 + n2 * 0.15, rad);
        float speedLine = rayMask * radMask * lineAmt;

        ink = lerp(ink, 1.0 - ink, saturate(speedLine * 1.15));
    }

    float bw = lerp(ink, 1.0 - ink, invFlash);
    float3 rgb = SpDither8(saturate(bw.xxx), SpUvToPixel(e.uv, e.aspect, 1080.0));
    return float4(rgb, e.color.a);
}
