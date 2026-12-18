// Inner Glow / Inner Shadow: interior glow or shadow along alpha or frame edges.
// sparky:frame
//
// values  : rgba Color
// values2 : x Mode (0=Add, 1=Multiply, 2=Normal)  y Size (px)  z Opacity (%)  w Choke (%)
// values3 : x Offset X (px)  y Offset Y (px)  z Source (0=Alpha Edge, 1=Frame Edge)

float4 Effect(EffectInput e)
{
    float op = saturate(e.values2.z / 100.0);
    if (op < 0.002 || e.color.a < 0.002)
        return e.color;

    int    mode   = (int)(e.values2.x + 0.5);
    float  sizePx = clamp(e.values2.y, 1.0, 80.0);
    float  choke  = clamp(e.values2.w / 100.0, 0.0, 0.95);
    float2 offPx  = e.values3.xy;
    int    source = (int)(e.values3.z + 0.5);

    float2 texel = float2(1.0 / max(e.aspect * 1080.0, 1.0), 1.0 / 1080.0);
    float2 offUv = offPx * texel;
    float  edgeFactor = 0.0;

    if (source == 1) // Frame Edge
    {
        float2 uv = e.uv - offUv;
        float2 dEdge = min(uv, 1.0 - uv) / texel;
        float  minD  = min(dEdge.x, dEdge.y);
        edgeFactor = 1.0 - smoothstep(sizePx * choke * 0.5, sizePx, minD);
    }
    else // Alpha Edge
    {
        static const float2 dirs[8] = {
            float2( 1.0,  0.0), float2(-1.0,  0.0),
            float2( 0.0,  1.0), float2( 0.0, -1.0),
            float2( 0.7071,  0.7071), float2(-0.7071,  0.7071),
            float2( 0.7071, -0.7071), float2(-0.7071, -0.7071)
        };
        float sumOutside = 0.0;
        float wSum = 0.0;

        [unroll] for (int r = 1; r <= 2; r++)
        {
            float ring = (float)r * 0.5;
            float w = (r == 1) ? 1.2 : 0.8;
            [unroll] for (int d = 0; d < 8; d++)
            {
                float2 suv = e.uv - offUv + dirs[d] * texel * sizePx * ring;
                float a = (suv.x < 0.0 || suv.x > 1.0 || suv.y < 0.0 || suv.y > 1.0)
                    ? 0.0
                    : Fetch(suv).a;
                sumOutside += (1.0 - a) * w;
                wSum += w;
            }
        }
        float raw = sumOutside / max(wSum, 1e-4);
        edgeFactor = smoothstep(0.02, max(0.05, 1.0 - choke * 0.85), raw);
    }

    float k = saturate(edgeFactor * op);
    float3 glowRgb = e.values.rgb;
    float3 outRgb  = e.color.rgb;

    if (mode == 0) // Inner Glow (Add)
        outRgb = saturate(e.color.rgb + glowRgb * k);
    else if (mode == 1) // Inner Shadow (Multiply)
        outRgb = lerp(e.color.rgb, e.color.rgb * glowRgb, k);
    else // Normal Blend
        outRgb = lerp(e.color.rgb, glowRgb, k);

    return float4(outRgb, e.color.a);
}
