// Blockbuster Teal & Orange: cinema shadow/highlight split grade.
// sparky:pointwise
// sparky:linear
float4 Effect(EffectInput e)
{
    float inten = saturate(e.values.x / 100.0);
    float teal  = saturate(e.values.y / 100.0);
    float orang = saturate(e.values.z / 100.0);
    float contr = e.values.w / 100.0;
    float3 lin = SpSrgbToLinear(max(e.color.rgb, 0.0));
    float lum = SpLuma(lin);
    float3 grade = max(SpContrast(lin, contr, 0.18), 0.0);
    grade = lerp(grade, grade * float3(0.75, 1.08, 1.25) + float3(0.0, 0.015, 0.025), teal * (1.0 - smoothstep(0.05, 0.45, lum)));
    grade = lerp(grade, grade * float3(1.22, 1.02, 0.78), orang * smoothstep(0.25, 0.85, lum));
    float3 outLin = SpTonemapAgx(max(lerp(lin, grade, inten), 0.0) * 1.12);
    return float4(SpDither8(SpLinearToSrgb(saturate(outLin)), SpUvToPixel(e.uv, e.aspect, 1080.0)), e.color.a);
}
