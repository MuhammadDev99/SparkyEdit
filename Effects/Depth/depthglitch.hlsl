// Depth Glitch: the picture tears, shifts and splits its colours only beyond a depth (or only in front of it), so the background glitches while the subject stays clean.
// sparky:depth   <- marker: depth of the clip (Depth panel); FetchDepth / HasDepth come from kPSAuxDecl in Native/SceneRenderer/Shaders/LayerShaders.h
// Contract: kPSEffectDecl in Native/SceneRenderer/Shaders/LayerShaders.h. e.color = the layer so far, Fetch(uv) = this effect's input picture, e.values = the params below in order.
//
// values : x Depth (% of the range where the glitch begins)   y Softness (%)   z Amount (% of the width)   w Blocks (rows)
// values2: x Speed (steps per second)   y Colour Split (% of the width)   z Region (0 = beyond Depth, 1 = in front of it)
//
// Without depth the picture is returned unchanged.

float4 Effect(EffectInput e)
{
    if (HasDepth() < 0.5)
        return e.color;

    float d    = FetchDepth(e.uv);
    float th   = e.values.x / 100.0;
    float soft = max(e.values.y / 100.0, 0.005);
    float far_ = smoothstep(th - soft, th + soft, d);
    float mask = e.values2.z > 0.5 ? 1.0 - far_ : far_;
    if (mask < 0.002)
        return e.color;

    float rows  = max(e.values.w, 2.0);
    float step_ = floor(e.time * max(e.values2.x, 0.1));
    float row   = floor(e.uv.y * rows);
    float h     = SpHash12(float2(row, step_));
    float on    = step(0.55, h);                                          // some rows tear, most stay
    float shift = (SpHash12(float2(row + 17.0, step_)) - 0.5) * 2.0 * on * e.values.z / 100.0;
    float split = e.values2.y / 100.0 * on;

    float2 uv = float2(e.uv.x + shift, e.uv.y);
    float4 g;
    g.r = Fetch(uv + float2(split, 0.0)).r;
    float4 mid = Fetch(uv);
    g.g = mid.g;
    g.b = Fetch(uv - float2(split, 0.0)).b;
    g.a = mid.a;
    return lerp(e.color, g, mask);
}
