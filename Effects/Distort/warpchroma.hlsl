// Chromatic Warp: multi-wavelength spectral smear (Radial Zoom, Directional, Swirl).
// sparky:frame
//
// values  : x Amount (%)  y Mode (0=Radial, 1=Directional, 2=Swirl)  z Angle (deg)  w Samples
// values2 : xy Centre (uv)  z Falloff (%)  w Edge Mode (0=Clamp, 1=Mirror)

float4 ChromaFetch(float2 uv, int edge)
{
    if (edge == 1)
        return Fetch(1.0 - abs(float2(SpMod(uv.x, 2.0), SpMod(uv.y, 2.0)) - 1.0));
    return Fetch(saturate(uv));
}

float3 SpectralWeight(float t)
{
    // Smooth 3-lobe RGB weights across t in [0, 1]
    float r = smoothstep(0.55, 0.0, t);
    float g = 1.0 - abs(t - 0.5) * 2.0;
    g = saturate(g * 1.15);
    float b = smoothstep(0.45, 1.0, t);
    return float3(r, g, b) + 0.02;
}

float4 Effect(EffectInput e)
{
    float amt = e.values.x / 100.0;
    if (abs(amt) < 0.002)
        return e.color;

    int    mode    = (int)(e.values.y + 0.5);
    float  ang     = radians(e.values.z);
    int    samples = clamp((int)(e.values.w + 0.5), 6, 24);
    float2 ctr     = e.values2.xy;
    float  falloff = saturate(e.values2.z / 100.0);
    int    edge    = (int)(e.values2.w + 0.5);

    float2 d   = (e.uv - ctr) * float2(e.aspect, 1.0);
    float  r   = length(d);
    float  env = lerp(1.0, smoothstep(0.0, 0.65, r), falloff);
    float2 dir = float2(cos(ang), sin(ang));

    float3 sumC = float3(0.0, 0.0, 0.0);
    float3 sumW = float3(0.0, 0.0, 0.0);
    float  sumA = 0.0;

    [loop] for (int i = 0; i < 24; i++)
    {
        if (i >= samples)
            break;
        float  t = ((float)i + 0.5) / (float)samples;
        float  s = t * 2.0 - 1.0;
        float2 uv;

        if (mode == 0) // Radial Zoom
        {
            float scale = 1.0 + s * amt * 0.14 * env;
            uv = (d * scale) / float2(e.aspect, 1.0) + ctr;
        }
        else if (mode == 1) // Directional
        {
            float2 off = dir * (s * amt * 0.045 * env);
            uv = e.uv + float2(off.x / max(e.aspect, 0.1), off.y);
        }
        else // Swirl
        {
            float theta = s * amt * 0.25 * env;
            float cs = cos(theta), sn = sin(theta);
            float2 rotD = float2(d.x * cs - d.y * sn, d.x * sn + d.y * cs);
            uv = rotD / float2(e.aspect, 1.0) + ctr;
        }

        float4 c = ChromaFetch(uv, edge);
        float3 w = SpectralWeight(t);
        sumC += c.rgb * w;
        sumW += w;
        sumA += c.a;
    }

    return float4(sumC / max(sumW, 1e-4), sumA / (float)samples);
}
