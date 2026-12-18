// Oil Paint: 4-quadrant Kuwahara filter with canvas weave and saturation boost.
// sparky:frame
//
// values  : x Brush Radius (px)  y Sharpness (%)  z Saturation (%)  w Canvas Texture (%)
// values2 : x Mix (%)

float4 Effect(EffectInput e)
{
    float mixA = saturate(e.values2.x / 100.0);
    if (mixA < 0.002)
        return e.color;

    float rad    = clamp(e.values.x, 1.0, 8.0);
    float sharp  = saturate(e.values.y / 100.0);
    float sat    = max(e.values.z / 100.0, 0.0);
    float canvas = saturate(e.values.w / 100.0);

    float2 texel = float2(1.0 / max(e.aspect * 1080.0, 1.0), 1.0 / 1080.0) * (rad * 0.45);

    float3 m[4];
    float3 s2[4];
    [unroll] for (int q = 0; q < 4; q++)
    {
        m[q]  = float3(0.0, 0.0, 0.0);
        s2[q] = float3(0.0, 0.0, 0.0);
    }

    // 4 overlapping 3x3 quadrants around center
    [unroll] for (int qy = 0; qy < 2; qy++)
    {
        [unroll] for (int qx = 0; qx < 2; qx++)
        {
            int idx = qy * 2 + qx;
            float ox = (qx == 0) ? -1.0 : 1.0;
            float oy = (qy == 0) ? -1.0 : 1.0;
            [unroll] for (int j = 0; j < 3; j++)
            {
                [unroll] for (int i = 0; i < 3; i++)
                {
                    float2 off = float2((float)i * ox, (float)j * oy) * texel;
                    float3 c   = Fetch(saturate(e.uv + off)).rgb;
                    m[idx]  += c;
                    s2[idx] += c * c;
                }
            }
            m[idx]  /= 9.0;
            s2[idx]  = abs(s2[idx] / 9.0 - m[idx] * m[idx]);
        }
    }

    float  qPower = lerp(2.0, 14.0, sharp);
    float3 sumCol = float3(0.0, 0.0, 0.0);
    float  sumW   = 0.0;

    [unroll] for (int k = 0; k < 4; k++)
    {
        float v = s2[k].r + s2[k].g + s2[k].b;
        float w = 1.0 / pow(max(v, 1e-4), qPower * 0.5);
        sumCol += m[k] * w;
        sumW   += w;
    }

    float3 paint = sumCol / max(sumW, 1e-4);

    // Saturation boost
    float l = SpLuma(paint);
    paint = saturate(lerp(l.xxx, paint, sat));

    // Subtle canvas weave
    if (canvas > 0.005)
    {
        float2 cp = e.uv * float2(e.aspect, 1.0) * 260.0;
        float  weave = (sin(cp.x) * sin(cp.y)) * 0.055 * canvas;
        paint = saturate(paint + weave.xxx);
    }

    return float4(lerp(e.color.rgb, paint, mixA), e.color.a);
}
