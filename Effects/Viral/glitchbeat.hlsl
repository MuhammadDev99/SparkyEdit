// Glitch Beat Strobe: animated block displacement + glowing white/inverted glitch rectangles + RGB split + scan-tears.
// values  : x Glitch Amount (%)  y Glow Blocks (%)  z RGB Split (%)  w Block Size (%)
// values2 : x Speed              y Invert Blocks (%)

float4 Effect(EffectInput e)
{
    float amt    = saturate(e.values.x / 100.0);
    float glowB  = saturate(e.values.y / 100.0);
    float rgbAmt = saturate(e.values.z / 100.0);
    float bSize  = clamp(e.values.w / 100.0, 0.1, 1.0);
    float speed  = max(e.values2.x, 1.0);
    float invB   = saturate(e.values2.y / 100.0);

    if (amt < 0.001 && glowB < 0.001 && rgbAmt < 0.001)
        return e.color;

    float tStep = floor(e.time * speed);

    // Coarse vertical/block grid for glowing rectangles
    float2 grid = float2(lerp(18.0, 4.0, bSize), lerp(28.0, 6.0, bSize));
    float2 cell = floor(e.uv * grid);
    float  hBlock = SpHash13(float3(cell, tStep));
    float  hRect  = SpHash13(float3(cell * 0.5 + 7.1, tStep + 3.0));

    // Horizontal scan-tear displacement
    float row = floor(e.uv.y * lerp(60.0, 14.0, bSize));
    float hRow = SpHash12(float2(row, tStep));
    float tearMask = step(1.0 - amt * 0.35, hRow);
    float tearShift = (hRow - 0.5) * 2.0 * amt * 0.08 * tearMask;

    // Block shift
    float shiftMask = step(1.0 - amt * 0.25, hBlock);
    float blockShift = (SpHash13(float3(cell, tStep + 19.0)) - 0.5) * 0.09 * shiftMask * amt;

    float2 uvG = saturate(e.uv + float2(tearShift + blockShift, 0.0));

    // RGB split
    float ca = rgbAmt * amt * 0.025 * (0.4 + 0.6 * tearMask + 0.6 * shiftMask);
    float3 col;
    col.r = Fetch(saturate(uvG + float2( ca, 0.0))).r;
    col.g = Fetch(uvG).g;
    col.b = Fetch(saturate(uvG + float2(-ca, 0.0))).b;

    // Inverted glitch blocks
    float invMask = step(1.0 - invB * 0.22, hRect);
    col = lerp(col, 1.0 - col, invMask * 0.85);

    // Glowing translucent white/ice glitch rectangles
    float glowMask = step(1.0 - glowB * 0.20, SpHash13(float3(cell + 11.3, tStep + 5.0)));
    col = lerp(col, SpBlendScreen(col, float3(0.92, 0.96, 1.0)), glowMask * glowB * 0.78);

    col = SpDither8(saturate(col), SpUvToPixel(e.uv, e.aspect, 1080.0));
    return float4(col, e.color.a);
}
