// sparky:linear
// Color Wheels: lift / gamma / gain, each a colour offset (R, G, B) plus a master, all in percent (-100..100).
// Contract: kPSEffectDecl in Native/SceneRenderer/Shaders/LayerShaders.h. e.color = the layer so far (straight alpha), e.values = floats 0..3, values2 = 4..7, values3 = 8..11.
//   values  = Lift  R, G, B, master      values2 = Gamma R, G, B, master      values3 = Gain R, G, B, master
// The Color panel's wheels write R, G, B so that they sum to zero (a pure colour shift, no brightness change); the master moves brightness only.
float4 Effect(EffectInput e)
{
    float3 lift  = (e.values.xyz  + e.values.w)  * 0.0025; // +-100 = +-0.25 added to the shadows (white stays put)
    float3 gamma = (e.values2.xyz + e.values2.w) * 0.01;   // +-100 = the midtone exponent 2^-+1 (positive = brighter midtones)
    float3 gain  = (e.values3.xyz + e.values3.w) * 0.01;   // +-100 = the highlights times 0..2

    float3 rgb = e.color.rgb;
    rgb = rgb * (1.0 + gain);
    rgb = rgb + lift * (1.0 - rgb);
    rgb = pow(max(rgb, 0.0), exp2(-gamma));

    return float4(saturate(rgb), e.color.a);
}
