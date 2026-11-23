// Glitch: the picture is cut into horizontal bands that re-roll a few times a second; some bands slide sideways and tear their red / blue channels apart.
// Contract: kPSEffectDecl in Native/SceneRenderer/Shaders/LayerShaders.h. e.color = the layer so far, Fetch(uv) = this effect's input picture (the result of the effects before it), e.values = the params below in order.

float H(float2 p)
{
    float3 p3 = frac(float3(p.xyx) * 0.1031);
    p3 += dot(p3, p3.yzx + 33.33);
    return frac((p3.x + p3.y) * p3.z);
}

float4 Effect(EffectInput e)
{
    float inten = e.values.x / 100.0;
    float band = max(0.005, e.values.y / 100.0);
    float step_ = floor(e.time * 12.0 * max(0.0, e.values.z));          // the pattern re-rolls up to 12 times a second
    float row = floor(e.uv.y / band);
    float rnd = H(float2(row, step_));
    float active_ = rnd > (1.0 - inten * 0.6) ? 1.0 : 0.0;             // which bands are hit
    float shift = (H(float2(row * 3.1, step_ + 7.0)) - 0.5) * 0.25 * inten * active_;

    // an occasional vertical block jump
    float blockRow = floor(e.uv.y / (band * 3.0));
    float jump = H(float2(blockRow, step_ + 19.0)) > (1.0 - inten * 0.12) ? (H(float2(blockRow, step_)) - 0.5) * 0.1 : 0.0;

    float tear = (e.values.w / 100.0) * 0.02 * active_ * inten * 2.0;
    float2 uv = float2(e.uv.x + shift, e.uv.y + jump);
    float4 g = Fetch(frac(uv));
    float4 r = Fetch(frac(uv + float2(tear, 0)));
    float4 b = Fetch(frac(uv - float2(tear, 0)));
    return float4(r.r, g.g, b.b, g.a);
}
