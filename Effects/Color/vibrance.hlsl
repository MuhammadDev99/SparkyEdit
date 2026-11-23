// Vibrance: a saturation boost that weighs by how muted each pixel is, so skin tones and strong colours do not clip.
// Contract: kPSEffectDecl in Native/SceneRenderer/Shaders/LayerShaders.h. e.color = the layer so far, Fetch(uv) = this effect's input picture (the result of the effects before it), e.values = the params below in order.

float4 Effect(EffectInput e)
{
    float3 c = e.color.rgb;
    float mx = max(c.r, max(c.g, c.b));
    float mn = min(c.r, min(c.g, c.b));
    float sat = mx - mn;                                   // 0 = grey, 1 = fully vivid
    float k = e.values.x / 100.0;
    float amt = k * (1.0 - sat);                           // muted pixels move most
    if (k < 0.0)
        amt = k;                                           // reducing: a plain desaturation
    float l = dot(c, float3(0.2126, 0.7152, 0.0722));
    return float4(saturate(lerp(l.xxx, c, 1.0 + amt)), e.color.a);
}
