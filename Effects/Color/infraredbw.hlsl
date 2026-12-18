// Infrared Wood Effect B&W: white glowing foliage & pitch-black skies.
// sparky:pointwise
float4 Effect(EffectInput e)
{
    float inten = saturate(e.values.x / 100.0);
    float fol = e.values.y / 100.0;
    float sky = saturate(e.values.z / 100.0);
    float3 src = e.color.rgb;
    float gDom = saturate((src.g - max(src.r, src.b) * 0.85) * 3.5);
    float bDom = saturate((src.b - max(src.r, src.g) * 0.85) * 3.5);
    float ir = saturate(SpLuma(src) + gDom * fol * 0.65 - bDom * sky * 0.65);
    ir = saturate((ir - 0.5) * 1.25 + 0.5);
    return float4(lerp(src, ir.xxx, inten), e.color.a);
}
