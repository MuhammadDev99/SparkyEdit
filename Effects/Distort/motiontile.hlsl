// Motion Tile: infinite wrap-around or mirrored edge tiling with alternating-row phase shift.
// sparky:frame
//
// values  : x Offset X (%)  y Offset Y (%)  z Tile Scale (%)  w Mirror Edges (0/1)
// values2 : x Phase Shift (%)

float4 Effect(EffectInput e)
{
    float scale  = max(e.values.z / 100.0, 0.05);
    float2 off   = float2(e.values.x, e.values.y) / 100.0;
    bool  mirror = e.values.w > 0.5;
    float phase  = e.values2.x / 100.0;

    float2 uv = (e.uv - 0.5) / scale + 0.5 - off;
    float  row = floor(uv.y);
    if (abs(phase) > 0.001 && abs(SpMod(row, 2.0) - 1.0) < 0.5)
        uv.x += phase;

    float2 q = mirror ? (1.0 - abs(float2(SpMod(uv.x, 2.0), SpMod(uv.y, 2.0)) - 1.0)) : frac(uv);
    return Fetch(q);
}
