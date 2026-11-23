// Lens Blur: a disc shaped (bokeh) blur where bright spots turn into round discs, not a Gaussian smear. MULTI PASS (Stage 06): the picture is gathered over a golden angle disc at half size (highlights weigh
// more, so they bloom into discs), then mixed back over the sharp picture. With `sparky:depth` and a depth picture the blur grows away from the focus depth (rack focus on flat footage); without depth it blurs everything.
// values : x Radius (% of the picture height)   y Highlight boost (%)   z Focus depth (%, 0 = near, 100 = far)   w Focus range (%, only with depth)
// sparky:multipass
// sparky:depth

float4 Gather(EffectInput e)
{
    float  r   = e.values.x / 100.0;
    float  amt = 1.0;
    if (HasDepth() > 0.5)
    {
        float d = FetchDepth(e.uv);
        amt = saturate((abs(d - e.values.z / 100.0) - 0.5 * e.values.w / 100.0) / max(0.25, e.values.w / 100.0));
    }
    float3 s = float3(0.0, 0.0, 0.0);
    float  a = 0.0, tw = 0.0;
    [unroll] for (int i = 0; i < 28; i++)
    {
        float  t   = ((float)i + 0.5) / 28.0;
        float  ang = (float)i * 2.39996323;
        float2 off = float2(cos(ang), sin(ang)) * sqrt(t) * r * amt;
        off.x     /= e.aspect;
        float4 p   = FetchPremul(e.uv + off);
        float  l   = dot(p.rgb, float3(0.2126, 0.7152, 0.0722));
        float  w   = 1.0 + (e.values.y / 100.0) * 6.0 * l * l;
        s += p.rgb * w;
        a += p.a * w;
        tw += w;
    }
    return float4(s / tw, a / tw); // premultiplied
}

float4 Final(EffectInput e)
{
    float4 g = FetchPass(SPARKY_PASS_GATHER, e.uv); // straight alpha
    return g;                                         // the strength / mask mix with the sharp picture is done by the host (the final pass reads "source")
}
