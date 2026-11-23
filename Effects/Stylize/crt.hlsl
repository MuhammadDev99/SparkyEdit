// CRT: barrel distortion, scanlines, an RGB phosphor triad and a slight flicker; outside the curved glass it is black.
// Contract: kPSEffectDecl in Native/SceneRenderer/Shaders/LayerShaders.h. e.color = the layer so far, Fetch(uv) = this effect's input picture (the result of the effects before it), e.values = the params below in order.

float4 Effect(EffectInput e)
{
    float2 p = e.uv * 2.0 - 1.0;
    float k = e.values.x / 100.0 * 0.25;
    float2 q = p * (1.0 + k * dot(p, p));                      // barrel
    float2 uv = q * 0.5 + 0.5;
    float inside = (uv.x >= 0.0 && uv.x <= 1.0 && uv.y >= 0.0 && uv.y <= 1.0) ? 1.0 : 0.0;
    float3 c = Fetch(saturate(uv)).rgb;

    float rows = 270.0;
    float sl = 0.5 + 0.5 * cos(uv.y * rows * 6.2831853);
    c *= 1.0 - (e.values.y / 100.0) * 0.55 * sl;

    float px = floor(e.uv.x * e.aspect * 1080.0 / 3.0);        // a triad every three pixels
    float3 tri = float3(px % 3.0 < 1.0, px % 3.0 >= 1.0 && px % 3.0 < 2.0, px % 3.0 >= 2.0);
    c *= lerp(float3(1, 1, 1), 0.55 + 0.9 * tri, e.values.z / 100.0);

    float flick = 1.0 - (e.values.w / 100.0) * 0.08 * sin(e.time * 60.0 + uv.y * 3.0);
    c *= flick;

    float edge = smoothstep(0.0, 0.04, min(min(uv.x, 1.0 - uv.x), min(uv.y, 1.0 - uv.y)));
    return float4(saturate(c) * inside * edge, e.color.a);
}
