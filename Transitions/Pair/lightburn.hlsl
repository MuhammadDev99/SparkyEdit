// Light Burn (PAIR transition): both clips are over-exposed toward a warm, blown-out white, the shot changes at the peak (hidden in the flash), and the exposure falls back on the new clip.
// Progress 0 is exactly the leaving clip and progress 1 exactly the arriving clip (the exposure is zero at both ends).
// Parameters (see lightburn.sptrans): t.values.x = Burn (how far the exposure goes), .y = Warmth (colour temperature of the light in kelvin), .z = Bloom (how much the light takes over).
float4 Transition(PairInput t)
{
    float p     = saturate(t.progress);
    float burn  = max(t.values.x, 0.0);
    float kelvin = clamp(t.values.y, 1000.0, 12000.0);
    float bloom = saturate(t.values.z);

    float w   = SpPulse(0.5, 0.5, p);                       // 0 at both ends, 1 at the peak
    float cut = SpSmootherstep(0.35, 0.65, p);              // the cut sits inside the flash

    float4 a = FetchFrom(t.uv);
    float4 b = FetchTo(t.uv);
    float4 o = SpUnpremul(SpPremul(a) * (1.0 - cut) + SpPremul(b) * cut);

    float3 tint = SpBlackbody(kelvin);
    float3 hot  = o.rgb * (1.0 + burn * w) + tint * bloom * burn * w * w;   // unclamped: values above 1 stay until the tonemap
    float3 mapped = SpTonemapAces(hot);
    o.rgb = lerp(o.rgb, mapped, saturate(w * 2.0));
    o.a   = max(o.a, saturate(bloom * w));
    return o;
}
