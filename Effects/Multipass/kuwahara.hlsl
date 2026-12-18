// Anisotropic Kuwahara: structure-tensor flow-guided painterly filter.
// values : x Radius (px)   y Anisotropy (%)   z Sharpness   w Ink Edges (%)
// values2: x Saturation (%)   y Mix (%)
// sparky:multipass

float4 Tensor(EffectInput e)
{
    float2 px = PassTexel();
    float tl = SpLuma(Fetch(e.uv + float2(-px.x, -px.y)).rgb);
    float tc = SpLuma(Fetch(e.uv + float2(  0.0, -px.y)).rgb);
    float tr = SpLuma(Fetch(e.uv + float2( px.x, -px.y)).rgb);
    float ml = SpLuma(Fetch(e.uv + float2(-px.x,   0.0)).rgb);
    float mr = SpLuma(Fetch(e.uv + float2( px.x,   0.0)).rgb);
    float bl = SpLuma(Fetch(e.uv + float2(-px.x,  px.y)).rgb);
    float bc = SpLuma(Fetch(e.uv + float2(  0.0,  px.y)).rgb);
    float br = SpLuma(Fetch(e.uv + float2( px.x,  px.y)).rgb);

    float gx = (-tl - 2.0 * ml - bl + tr + 2.0 * mr + br) * 0.25;
    float gy = (-tl - 2.0 * tc - tr + bl + 2.0 * bc + br) * 0.25;

    return float4(gx * gx, gx * gy, gy * gy, 1.0);
}

float4 SmoothTensor(EffectInput e)
{
    float2 px = PassTexel();
    float3 sum = float3(0.0, 0.0, 0.0);
    float wSum = 0.0;

    [unroll] for (int y = -2; y <= 2; y++)
    {
        [unroll] for (int x = -2; x <= 2; x++)
        {
            float w = exp(-0.22 * (float)(x * x + y * y));
            sum += Fetch(e.uv + float2(x, y) * px).rgb * w;
            wSum += w;
        }
    }

    float3 t = sum / wSum;
    float E = t.x, F = t.y, G = t.z;
    float disc = sqrt(max((E - G) * (E - G) + 4.0 * F * F, 0.0));
    float l1 = 0.5 * (E + G + disc);
    float l2 = 0.5 * (E + G - disc);

    float2 v = float2(l1 - E, -F);
    float  vLen = length(v);
    float2 dir = (vLen > 1e-5) ? (v / vLen) : float2(1.0, 0.0);
    float  aniso = (l1 + l2 > 1e-5) ? saturate((l1 - l2) / (l1 + l2)) : 0.0;

    // Pack signed direction into 0..1 for safe texture storage
    return float4(dir.x * 0.5 + 0.5, dir.y * 0.5 + 0.5, aniso, 1.0);
}

float4 Final(EffectInput e)
{
    float2 px     = PassTexel();
    float  radius = clamp(e.values.x, 1.5, 10.0);
    float  ecc    = saturate(e.values.y / 100.0);
    float  sharp  = clamp(e.values.z, 1.0, 16.0);
    float  inkAmt = saturate(e.values.w / 100.0);
    float  sat    = e.values2.x / 100.0;
    float  mixAmt = saturate(e.values2.y / 100.0);

    float3 flow = FetchPass(SPARKY_PASS_SMOOTH, e.uv).rgb;
    float2 dir  = normalize(flow.xy * 2.0 - 1.0);
    float  aniso = flow.z * ecc;

    float sx = 1.0 + aniso * 1.1;
    float sy = 1.0 / (1.0 + aniso * 0.75);
    float2x2 rot = float2x2(dir.x, -dir.y, dir.y, dir.x);

    float3 m[8];
    float3 s[8];
    float  cnt[8];
    [unroll] for (int k = 0; k < 8; k++)
    {
        m[k] = float3(0.0, 0.0, 0.0);
        s[k] = float3(0.0, 0.0, 0.0);
        cnt[k] = 0.0;
    }

    int r = (int)ceil(radius);
    [unroll] for (int j = -4; j <= 4; j++)
    {
        [unroll] for (int i = -4; i <= 4; i++)
        {
            float2 v = float2(i, j) * (radius / 4.0);
            float2 d = mul(rot, float2(v.x * sx, v.y * sy));
            float3 c = Fetch(e.uv + d * px).rgb;

            float ang = atan2((float)j, (float)i) + 3.14159265;
            int sec = clamp((int)floor(ang * (8.0 / 6.2831853)), 0, 7);

            float w = exp(-0.08 * (float)(i * i + j * j));
            m[sec] += c * w;
            s[sec] += c * c * w;
            cnt[sec] += w;
        }
    }

    float3 outRgb = float3(0.0, 0.0, 0.0);
    float  wTotal = 0.0;
    float  minVar = 10.0;

    [unroll] for (int k2 = 0; k2 < 8; k2++)
    {
        float3 mean = m[k2] / max(cnt[k2], 1e-4);
        float3 var3 = max(s[k2] / max(cnt[k2], 1e-4) - mean * mean, 0.0);
        float  var  = var3.r + var3.g + var3.b;
        minVar = min(minVar, var);
        float  wk   = 1.0 / (1.0 + pow(max(var * 24.0, 1e-4), 0.5 * sharp));
        outRgb += mean * wk;
        wTotal += wk;
    }

    outRgb /= max(wTotal, 1e-4);
    outRgb = SpSaturation(outRgb, sat);

    if (inkAmt > 0.001)
    {
        float edge = saturate(sqrt(minVar) * 4.5);
        outRgb *= 1.0 - edge * inkAmt * 0.65;
    }

    float3 finalRgb = lerp(e.color.rgb, saturate(outRgb), mixAmt);
    return float4(finalRgb, e.color.a);
}
