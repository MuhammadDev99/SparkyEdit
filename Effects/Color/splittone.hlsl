// Split Tone: shadows and highlights each get a colour (alpha = strength); Balance moves the split point.
// Contract: kPSEffectDecl in Native/SceneRenderer/Shaders/LayerShaders.h. e.color = the layer so far, Fetch(uv) = this effect's input picture (the result of the effects before it), e.values = the params below in order.

// values = shadow colour (rgb + strength), values2 = highlight colour (rgb + strength), values3.x = balance
float4 Effect(EffectInput e)
{
    float l = dot(e.color.rgb, float3(0.2126, 0.7152, 0.0722));
    float mid = 0.5 + e.values3.x / 200.0;
    float hi = smoothstep(mid - 0.35, mid + 0.35, l);       // 0 in the shadows, 1 in the highlights
    float3 tone = lerp(e.values.rgb, e.values2.rgb, hi);
    float k = lerp(saturate(e.values.a), saturate(e.values2.a), hi);
    // soft light style blend: keeps the detail, moves the colour
    float3 toned = lerp(e.color.rgb, tone * (0.35 + 1.3 * l) , k);
    return float4(saturate(toned), e.color.a);
}
