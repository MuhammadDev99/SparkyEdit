// Whip Zoom: Sapphire S_BlurMoCurves-style zoom/pan/rotate with mirrored tiling, directional+radial motion blur, and chromatic dispersion.
// sparky:frame
//
// values  : x Zoom (%)  y Pan X (%)  z Pan Y (%)  w Rotation (deg)
// values2 : x Motion Blur (%)  y Chromatic (%)  z Edge Mode (0=Mirror, 1=Wrap, 2=Transparent)

float2 WhipEdge(float2 uv, int mode, out float mask)
{
    mask = 1.0;
    if (mode == 0)
    {
        float2 m = abs(float2(SpMod(uv.x, 2.0), SpMod(uv.y, 2.0)) - 1.0);
        return 1.0 - m;
    }
    if (mode == 1)
        return frac(uv);
    mask = (uv.x >= 0.0 && uv.x <= 1.0 && uv.y >= 0.0 && uv.y <= 1.0) ? 1.0 : 0.0;
    return saturate(uv);
}

float4 WhipTap(float2 uv, int mode, float chrom, float2 radialDir)
{
    if (chrom < 0.001)
    {
        float m;
        float2 q = WhipEdge(uv, mode, m);
        float4 s = Fetch(q);
        return float4(s.rgb * s.a * m, s.a * m);
    }
    float mr, mg, mb;
    float2 qr = WhipEdge(uv + radialDir * chrom, mode, mr);
    float2 qg = WhipEdge(uv, mode, mg);
    float2 qb = WhipEdge(uv - radialDir * chrom, mode, mb);
    float4 sr = Fetch(qr);
    float4 sg = Fetch(qg);
    float4 sb = Fetch(qb);
    float  a  = (sr.a * mr + sg.a * mg + sb.a * mb) / 3.0;
    return float4(sr.r * sr.a * mr, sg.g * sg.a * mg, sb.b * sb.a * mb, a);
}

float4 Effect(EffectInput e)
{
    float zoom    = max(e.values.x / 100.0, 0.05);
    float2 pan    = float2(e.values.y, e.values.z) / 100.0;
    float rot     = radians(e.values.w);
    float blurAmt = saturate(e.values2.x / 100.0);
    float chrom   = saturate(e.values2.y / 100.0) * 0.018;
    int   mode    = (int)(e.values2.z + 0.5);

    float2 p = SpCentered(e.uv, e.aspect);
    p = SpRotate(p, -rot) / zoom;
    float2 baseUv = SpUncentered(p, e.aspect) - pan;

    float2 vel = (baseUv - e.uv) * blurAmt * 0.65;
    float2 radialDir = e.uv - 0.5;
    float  velLen = length(vel);

    if (velLen < 0.0005 && blurAmt < 0.001)
    {
        float4 s = WhipTap(baseUv, mode, chrom, radialDir);
        return s.a > 0.0001 ? float4(s.rgb / s.a, s.a) : float4(0.0, 0.0, 0.0, 0.0);
    }

    float  jitter = SpIgn(SpUvToPixel(e.uv, e.aspect, 1080.0)) - 0.5;
    float4 sum = 0.0;
    const int TAPS = 12;
    [unroll]
    for (int i = 0; i < TAPS; i++)
    {
        float t = (((float)i + 0.5 + jitter) / (float)TAPS) - 0.5;
        sum += WhipTap(baseUv + vel * t, mode, chrom, radialDir);
    }
    sum /= (float)TAPS;
    return sum.a > 0.0001 ? float4(sum.rgb / sum.a, sum.a) : float4(0.0, 0.0, 0.0, 0.0);
}
