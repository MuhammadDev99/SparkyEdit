// Sharpen: original + amount * (original - blurred), the blur being a small ring of taps on its input picture.
// Contract: kPSEffectDecl in Native/SceneRenderer/Shaders/LayerShaders.h. e.color = the layer so far, Fetch(uv) = this effect's input picture (the result of the effects before it), e.values = the params below in order.

float4 Effect(EffectInput e)
{
    float r = e.values.y / 1000.0;                           // radius as a share of the picture height
    float2 o = float2(r / e.aspect, r);
    float3 blur = Fetch(e.uv).rgb * 0.25;
    blur += (Fetch(saturate(e.uv + float2( o.x, 0))).rgb + Fetch(saturate(e.uv + float2(-o.x, 0))).rgb
           + Fetch(saturate(e.uv + float2(0,  o.y))).rgb + Fetch(saturate(e.uv + float2(0, -o.y))).rgb) * 0.125;
    blur += (Fetch(saturate(e.uv + o)).rgb + Fetch(saturate(e.uv - o)).rgb
           + Fetch(saturate(e.uv + float2(o.x, -o.y))).rgb + Fetch(saturate(e.uv + float2(-o.x, o.y))).rgb) * 0.0625;
    float3 detail = e.color.rgb - blur;
    return float4(saturate(e.color.rgb + detail * (e.values.x / 100.0)), e.color.a);
}
