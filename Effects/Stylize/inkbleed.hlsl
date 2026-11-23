// sparky:frame   <- on a 3D object the noise pattern follows the object's own rectangle
// Ink Bleed: ink spreads over the picture in organic, slowly moving blots. The blots are domain-warped fractal noise (SparkyStd: SpCentered, SpDomainWarp, SpFbm, SpRemap, SpFill, SpPulse);
// the Amount slider moves a threshold through that noise, so 0 % is a clean picture and 100 % is covered. A darker rim and a faint stain outside each blot make it read as wet ink.
// Pointwise (it only uses e.color): it fuses into the pass in front of it and costs no pass of its own.
// Parameters (see inkbleed.speffect): values.x = Amount %, .y = Scale, .z = Warp, .w = Speed, values2.x = Softness %, values3 = Ink colour (linear r, g, b, opacity).

float4 Effect(EffectInput e)
{
    float amount = saturate(e.values.x / 100.0);
    float scale  = max(e.values.y, 0.1);
    float warp   = e.values.z;
    float speed  = e.values.w;
    float soft   = max(e.values2.x / 100.0, 0.005);
    float4 inkc  = e.values3;

    float2 p = SpCentered(e.uv, e.aspect) * scale;
    float2 w = SpDomainWarp(p, warp, e.time * speed * 0.25);
    float  n = saturate(SpRemap(SpFbm(w, 4), 0.2, 0.8, 0.0, 1.0));   // fractal noise mostly sits in 0.2..0.8: remapped, Amount 0..100 % goes from nothing to everything

    float t = lerp(1.0 + soft, -soft, amount);                       // the threshold the Amount moves through the noise
    float d = t - n;                                                 // below 0 = inside the ink
    float ink   = SpFill(d, soft);
    float rim   = SpPulse(-soft * 1.2, soft * 1.5, d);
    float stain = (1.0 - smoothstep(0.0, soft * 8.0, d)) * (1.0 - ink) * step(0.0, d);

    float3 c = e.color.rgb * (1.0 - 0.35 * stain * inkc.a);
    c = lerp(c, inkc.rgb * (1.0 - 0.5 * rim), ink * inkc.a);
    return float4(c, e.color.a);
}
