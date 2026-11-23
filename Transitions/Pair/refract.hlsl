// Refract (PAIR transition): the leaving clip's EDGES bend the arriving clip like a sheet of glass while it fades in, with a colour split and a bright rim on the edges.
// Progress 0 is exactly the leaving clip and progress 1 exactly the arriving clip (the bending peaks in the middle and is zero at both ends).
// Parameters (see refract.sptrans): t.values.x = Strength, .y = Dispersion, .z = Shine.
float LeavingLuma(float2 uv)
{
    return SpLuma(FetchFrom(uv).rgb);
}

float4 Transition(PairInput t)
{
    float p     = saturate(t.progress);
    float s     = clamp(t.values.x, 0.0, 0.5);
    float disp  = saturate(t.values.y);
    float shine = max(t.values.z, 0.0);
    float w     = 4.0 * p * (1.0 - p);

    const float e = 0.006;
    float2 g = float2(LeavingLuma(t.uv + float2(e, 0.0)) - LeavingLuma(t.uv - float2(e, 0.0)),
                      LeavingLuma(t.uv + float2(0.0, e)) - LeavingLuma(t.uv - float2(0.0, e)));
    float2 flow = SpCurl(t.uv * 3.0 + t.seed * 10.0, t.time * 0.5) * 0.25;   // a gentle wobble so flat areas bend too
    float2 off  = (g * 8.0 + flow) * s * w;

    float4 bc = FetchTo(t.uv + off);
    float4 br = FetchTo(t.uv + off * (1.0 + disp));
    float4 bb = FetchTo(t.uv + off * (1.0 - disp));
    float4 b  = float4(br.r, bc.g, bb.b, bc.a);
    float4 a  = FetchFrom(t.uv - off * 0.5);

    float reveal = SpSmootherstep(0.0, 1.0, p);
    float4 o = SpUnpremul(SpPremul(a) * (1.0 - reveal) + SpPremul(b) * reveal);

    float rim = saturate(length(g) * 6.0) * w;
    o.rgb += shine * rim * float3(1.0, 1.0, 1.0);
    o.a    = max(o.a, saturate(shine * rim));
    return o;
}
