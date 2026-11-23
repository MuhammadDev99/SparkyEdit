// Halftone: a rotated grid of dots; the dot radius grows with the darkness of the picture under its centre.
// Contract: kPSEffectDecl in Native/SceneRenderer/Shaders/LayerShaders.h. e.color = the layer so far, Fetch(uv) = this effect's input picture (the result of the effects before it), e.values = the params below in order.

float4 Effect(EffectInput e)
{
    float cell = max(3.0, e.values.x) / 1080.0;               // cell size as a share of the picture height
    float a = radians(e.values.y);
    float2x2 rot = float2x2(cos(a), -sin(a), sin(a), cos(a));
    float2 p = float2(e.uv.x * e.aspect, e.uv.y);             // square units
    float2 g = mul(rot, p) / cell;
    float2 id = floor(g) + 0.5;
    float2 f = g - id;                                         // -0.5..0.5 inside the cell
    float2 centre = mul(transpose(rot), id * cell);            // back to picture space
    float2 cuv = saturate(float2(centre.x / e.aspect, centre.y));
    float3 s = Fetch(cuv).rgb;
    float l = dot(s, float3(0.2126, 0.7152, 0.0722));
    float radius = sqrt(saturate(1.0 - l)) * 0.72;
    float soft = max(0.02, e.values.z / 100.0 * 0.5);
    float d = length(f);
    float dot_ = 1.0 - smoothstep(radius - soft * 0.5, radius + soft * 0.5, d);
    float3 ink = e.values.w > 0.5 ? saturate(s * 1.25) : float3(0, 0, 0);
    float3 paper = float3(1, 1, 1);
    return float4(lerp(paper, ink, dot_), e.color.a);
}
