// Edge Detect: Sobel filter on the luminance of its input picture. Show picture mixes the original back under the lines.
// Contract: kPSEffectDecl in Native/SceneRenderer/Shaders/LayerShaders.h. e.color = the layer so far, Fetch(uv) = this effect's input picture (the result of the effects before it), e.values = the params below in order.

float Lum(float2 uv) { return dot(Fetch(saturate(uv)).rgb, float3(0.2126, 0.7152, 0.0722)); }

float4 Effect(EffectInput e)
{
    float r = e.values.y / 1080.0;
    float2 o = float2(r / e.aspect, r);
    float tl = Lum(e.uv + float2(-o.x, -o.y)), t = Lum(e.uv + float2(0, -o.y)), tr = Lum(e.uv + float2(o.x, -o.y));
    float l  = Lum(e.uv + float2(-o.x, 0)),                                      rr = Lum(e.uv + float2(o.x, 0));
    float bl = Lum(e.uv + float2(-o.x,  o.y)), b = Lum(e.uv + float2(0,  o.y)), br = Lum(e.uv + float2(o.x,  o.y));
    float gx = -tl - 2.0 * l - bl + tr + 2.0 * rr + br;
    float gy = -tl - 2.0 * t - tr + bl + 2.0 * b + br;
    float edge = saturate(length(float2(gx, gy)) * (e.values.x / 100.0));
    float3 lines = e.values.w > 0.5 ? (1.0 - edge).xxx : edge.xxx;   // white lines on black, or black lines on white
    return float4(lerp(lines, e.color.rgb, saturate(e.values.z / 100.0)), e.color.a);
}
