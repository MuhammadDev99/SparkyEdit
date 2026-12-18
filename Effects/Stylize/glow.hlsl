// Glow: cinematic multi-octave linear-HDR optical bloom with Dual Kawase pyramid, Karis firefly suppression,
// exponential falloff, optional anamorphic stretch, subtle chromatic halation, and filmic highlight rolloff.
// sparky:multipass
// sparky:pad
// sparky:reach
//
// values  : x Threshold (%)  y Radius (% width)  z Intensity (%)  w Falloff (%)
// values2 : x Anamorphic (%) y Saturation (%)    z Chromatic (%)  w/values3.x pad room (reserved)

float3 GlowTapLinear(float2 uv)
{
    float4 s = Fetch(uv);
    return SpSrgbToLinear(max(s.rgb, 0.0)) * s.a;
}

float3 GlowKnee(float3 c, float thLin)
{
    float br   = max(c.r, max(c.g, c.b));
    float knee = max(thLin * 0.65, 0.04);
    float soft = clamp(br - thLin + knee, 0.0, 2.0 * knee);
    soft       = soft * soft / (4.0 * knee);
    float k    = max(soft, br - thLin) / max(br, 0.0001);
    return c * k;
}

float2 GlowKernelStep(EffectInput e, float baseMult)
{
    float spread = clamp(e.values.y / 3.0, 0.05, 8.5);
    float anam   = saturate(e.values2.x / 100.0);
    float2 dir   = float2(1.0 + 2.2 * anam, 1.0 - 0.6 * anam);
    return PassTexel() * (baseMult * spread) * dir;
}

// Pass 1: 2x2 Karis-averaged linear highlight extraction
float4 Bright(EffectInput e)
{
    float2 h  = 0.5 * PassTexel();
    float3 a  = GlowTapLinear(e.uv + float2(-h.x, -h.y));
    float3 b  = GlowTapLinear(e.uv + float2( h.x, -h.y));
    float3 c  = GlowTapLinear(e.uv + float2(-h.x,  h.y));
    float3 d  = GlowTapLinear(e.uv + float2( h.x,  h.y));
    float wa  = SpKarisWeight(a);
    float wb  = SpKarisWeight(b);
    float wc  = SpKarisWeight(c);
    float wd  = SpKarisWeight(d);
    float3 m  = (a * wa + b * wb + c * wc + d * wd) / max(wa + wb + wc + wd, 0.0001);
    float th  = SpSrgbToLinear(saturate(e.values.x / 100.0).xxx).x;
    return float4(GlowKnee(m, th), 1.0);
}

// Passes 2-4: Dual Kawase 5-tap downsample
float4 Down(EffectInput e)
{
    float2 o = GlowKernelStep(e, 0.5);
    float3 s = Fetch(e.uv).rgb * 4.0;
    s += Fetch(e.uv + float2(-o.x, -o.y)).rgb;
    s += Fetch(e.uv + float2( o.x, -o.y)).rgb;
    s += Fetch(e.uv + float2(-o.x,  o.y)).rgb;
    s += Fetch(e.uv + float2( o.x,  o.y)).rgb;
    return float4(s / 8.0, 1.0);
}

float3 UpSample(float2 uv, float2 o, int extraPass)
{
    float3 s = 0.0;
    s += Fetch(uv + float2(-2.0 * o.x, 0.0)).rgb;
    s += Fetch(uv + float2( 2.0 * o.x, 0.0)).rgb;
    s += Fetch(uv + float2(0.0, -2.0 * o.y)).rgb;
    s += Fetch(uv + float2(0.0,  2.0 * o.y)).rgb;
    s += Fetch(uv + float2(-o.x, -o.y)).rgb * 2.0;
    s += Fetch(uv + float2( o.x, -o.y)).rgb * 2.0;
    s += Fetch(uv + float2(-o.x,  o.y)).rgb * 2.0;
    s += Fetch(uv + float2( o.x,  o.y)).rgb * 2.0;
    return s / 12.0 + FetchPass(extraPass, uv).rgb;
}

// Pass 5: Dual Kawase upsample + down2
float4 Up2(EffectInput e)
{
    return float4(UpSample(e.uv, GlowKernelStep(e, 1.0), SPARKY_PASS_DOWN2), 1.0);
}

// Pass 6: Dual Kawase upsample + down1
float4 Up1(EffectInput e)
{
    return float4(UpSample(e.uv, GlowKernelStep(e, 1.0), SPARKY_PASS_DOWN1), 1.0);
}

float3 SampleChromatic(int passId, float2 uv, float2 disp)
{
    float r = FetchPass(passId, uv + disp).r;
    float g = FetchPass(passId, uv).g;
    float b = FetchPass(passId, uv - disp).b;
    return float3(r, g, b);
}

float3 FilmicRolloff(float3 c)
{
    const float kneeTop = 0.75;
    float maxC = max(c.r, max(c.g, c.b));
    if (maxC <= kneeTop)
        return c;
    float3 over   = max(c - kneeTop, 0.0);
    float3 rolled = min(c, kneeTop) + (1.0 - kneeTop) * (1.0 - exp(-over / (1.0 - kneeTop)));
    float  lum    = dot(rolled, float3(0.2126, 0.7152, 0.0722));
    float  desat  = saturate((maxC - kneeTop) * 0.25);
    return lerp(rolled, float3(1.0, 0.97, 0.92) * lum, desat * 0.45);
}

// Pass 7: Multi-octave exponential blend, optical dispersion, filmic rolloff, and transparent-safe compositing
float4 Final(EffectInput e)
{
    float falloff = saturate(e.values.w / 100.0);
    float chrom   = saturate(e.values2.z / 100.0);
    float2 disp   = (e.uv - 0.5) * chrom * (0.012 + 0.0025 * e.values.y);

    float3 gCore = FetchPass(SPARKY_PASS_BRIGHT, e.uv).rgb;
    float3 gMid  = chrom > 0.001 ? SampleChromatic(SPARKY_PASS_UP1, e.uv, disp * 0.65) : FetchPass(SPARKY_PASS_UP1, e.uv).rgb;
    float3 gWide = chrom > 0.001 ? SampleChromatic(SPARKY_PASS_UP2, e.uv, disp)        : FetchPass(SPARKY_PASS_UP2, e.uv).rgb;

    float w0 = lerp(1.10, 0.45, falloff);
    float w1 = lerp(0.55, 0.95, falloff);
    float w2 = lerp(0.20, 1.35, falloff);
    float3 glow = (gCore * w0 + gMid * w1 + gWide * w2) / (w0 + w1 + w2);

    glow = max(SpSaturation(glow, e.values2.y / 100.0), 0.0);
    glow *= (e.values.z / 100.0) * 1.45;

    bool room = e.values2.w > 0.0 || e.values3.x > 0.0;
    if (room)
    {
        float2 puv      = SparkyPassUv(e.uv);
        float  edgeDist = min(min(puv.x, 1.0 - puv.x), min(puv.y, 1.0 - puv.y));
        glow *= smoothstep(0.0, 0.08, edgeDist);
    }

    float3 srcLin   = SpSrgbToLinear(max(e.color.rgb, 0.0));
    float3 litSrgb  = SpLinearToSrgb(FilmicRolloff(srcLin + glow));
    float3 haloSrgb = SpLinearToSrgb(FilmicRolloff(glow));

    float  a     = e.color.a;
    float  ga    = saturate(max(haloSrgb.r, max(haloSrgb.g, haloSrgb.b)));
    float3 light = haloSrgb / max(ga, 0.0001);
    float  outA  = a + ga * (1.0 - a);
    float3 rgb   = (litSrgb * a + light * ga * (1.0 - a)) / max(outA, 0.0001);
    rgb          = outA > 0.0001 ? SpDither8(rgb, SpUvToPixel(e.uv, e.aspect, 1080.0)) : e.color.rgb;
    return float4(rgb, outA);
}
