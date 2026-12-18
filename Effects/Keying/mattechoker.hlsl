// Matte Choker: morphological alpha shrink/expand, edge softness, and contrast.
// sparky:frame
//
// values  : x Choke (%)  y Radius (px)  z Softness (%)  w Edge Contrast (%)
// values2 : x Invert Matte (0=Off, 1=On)

float4 Effect(EffectInput e)
{
    float choke    = clamp(e.values.x / 100.0, -1.0, 1.0);
    float radPx    = clamp(e.values.y, 0.5, 16.0);
    float soft     = saturate(e.values.z / 100.0);
    float contrast = saturate(e.values.w / 100.0);
    int   invM     = (int)(e.values2.x + 0.5);

    float2 texel = float2(1.0 / max(e.aspect * 1080.0, 1.0), 1.0 / 1080.0);
    float2 stepUv = texel * radPx;

    float minA = e.color.a;
    float maxA = e.color.a;
    float sumA = e.color.a;
    float cnt  = 1.0;

    static const float2 dirs[8] = {
        float2( 1.0,  0.0), float2(-1.0,  0.0),
        float2( 0.0,  1.0), float2( 0.0, -1.0),
        float2( 0.7071,  0.7071), float2(-0.7071,  0.7071),
        float2( 0.7071, -0.7071), float2(-0.7071, -0.7071)
    };

    [unroll] for (int r = 1; r <= 2; r++)
    {
        float ring = (float)r * 0.5;
        [unroll] for (int d = 0; d < 8; d++)
        {
            float2 suv = e.uv + dirs[d] * stepUv * ring;
            float a = (suv.x < 0.0 || suv.x > 1.0 || suv.y < 0.0 || suv.y > 1.0)
                ? 0.0
                : Fetch(suv).a;
            minA = min(minA, a);
            maxA = max(maxA, a);
            sumA += a;
            cnt += 1.0;
        }
    }

    float avgA = sumA / cnt;
    float morphA = choke >= 0.0
        ? lerp(e.color.a, minA, choke)
        : lerp(e.color.a, maxA, -choke);

    float a = lerp(morphA, avgA, soft * 0.75);

    float span = lerp(0.5, 0.04, contrast);
    a = smoothstep(0.5 - span, 0.5 + span, a);

    if (invM > 0)
        a = 1.0 - a;

    return float4(e.color.rgb, saturate(a));
}
