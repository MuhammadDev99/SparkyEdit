// Bloom HDR: glow that behaves like light. MULTI PASS (Stage 06): the highlights are cut out with a soft knee (Karis averaged, so a single bright pixel never flickers), blurred down a 3 level pyramid and back up
// (dual Kawase, in HDR: values above 1.0 survive), tinted and added to the picture in LINEAR light, then rolled off at the top and dithered in the final pass.
// Contract: the .speffect lists "passes"; this file has one function per pass and NO Effect function (docs/writing-effects.md, MULTI PASS). Inside a pass Fetch(uv) = the pass's input, FetchPass(SPARKY_PASS_X, uv) = an extra,
// PassTexel() = one texel of the pass's own texture.
//
// values : x Threshold (% of linear light)   y Knee (% of the threshold)   z Intensity (%)   w Spread (% of the kernel offset)
// values2: xyz Tint (rgb)
// sparky:multipass

float3 BloomLin(float3 rgb) { return SpSrgbToLinear(max(rgb, 0.0)); }

// the soft knee: 0 below the threshold, rising smoothly to "everything above the threshold" over the knee
float3 BloomKnee(float3 c, float threshold, float kneeFrac)
{
    float br   = max(c.r, max(c.g, c.b));
    float knee = max(threshold * kneeFrac, 0.0001);
    float soft = clamp(br - threshold + knee, 0.0, 2.0 * knee);
    soft       = soft * soft / (4.0 * knee);
    float k    = max(soft, br - threshold) / max(br, 0.0001);
    return c * k;
}

// pass "bright": 2x2 box of the source around each texel of the half size target, every tap weighted by its Karis weight (no fireflies), then the knee
float4 Bright(EffectInput e)
{
    float2 h = 0.5 * PassTexel();
    float3 a = BloomLin(FetchPremul(e.uv + float2(-h.x, -h.y)).rgb);
    float3 b = BloomLin(FetchPremul(e.uv + float2( h.x, -h.y)).rgb);
    float3 c = BloomLin(FetchPremul(e.uv + float2(-h.x,  h.y)).rgb);
    float3 d = BloomLin(FetchPremul(e.uv + float2( h.x,  h.y)).rgb);
    float wa = SpKarisWeight(a), wb = SpKarisWeight(b), wc = SpKarisWeight(c), wd = SpKarisWeight(d);
    float3 m = (a * wa + b * wb + c * wc + d * wd) / (wa + wb + wc + wd);
    return float4(BloomKnee(m, e.values.x / 100.0, e.values.y / 100.0), 1.0);
}

// passes "down1".."down3": dual Kawase downsample (centre x 4 + four corners), kernel offsets scaled by Spread
float4 Down(EffectInput e)
{
    float2 o = 0.5 * PassTexel() * (e.values.w / 100.0);
    float3 s = Fetch(e.uv).rgb * 4.0;
    s += Fetch(e.uv + float2(-o.x, -o.y)).rgb;
    s += Fetch(e.uv + float2( o.x, -o.y)).rgb;
    s += Fetch(e.uv + float2(-o.x,  o.y)).rgb;
    s += Fetch(e.uv + float2( o.x,  o.y)).rgb;
    return float4(s / 8.0, 1.0);
}

// passes "up2", "up1": dual Kawase upsample (8 taps) of the smaller level, plus the level of the way down that has the same size (this pass's one "extra"; a pass that is not an extra reads black)
float4 Up(EffectInput e)
{
    float2 o = PassTexel() * (e.values.w / 100.0);
    float3 s = float3(0.0, 0.0, 0.0);
    s += Fetch(e.uv + float2(-2.0 * o.x, 0.0)).rgb;
    s += Fetch(e.uv + float2( 2.0 * o.x, 0.0)).rgb;
    s += Fetch(e.uv + float2(0.0, -2.0 * o.y)).rgb;
    s += Fetch(e.uv + float2(0.0,  2.0 * o.y)).rgb;
    s += Fetch(e.uv + float2(-o.x, -o.y)).rgb * 2.0;
    s += Fetch(e.uv + float2( o.x, -o.y)).rgb * 2.0;
    s += Fetch(e.uv + float2(-o.x,  o.y)).rgb * 2.0;
    s += Fetch(e.uv + float2( o.x,  o.y)).rgb * 2.0;
    float3 below = FetchPass(SPARKY_PASS_DOWN2, e.uv).rgb + FetchPass(SPARKY_PASS_DOWN1, e.uv).rgb;
    return float4(s / 12.0 + below, 1.0);
}

// pass "final": the picture + the glow in linear light, a shoulder for the highlights, back to display values, dithered. e.color = the source (this pass reads "source").
float4 Final(EffectInput e)
{
    float3 glow = FetchPass(SPARKY_PASS_UP1, e.uv).rgb * (e.values.z / 100.0) * e.values2.rgb;
    float3 c    = BloomLin(e.color.rgb) + glow * e.color.a;
    const float kneeTop = 0.8;
    float3 over = max(c - kneeTop, 0.0);
    c           = min(c, kneeTop) + (1.0 - kneeTop) * (1.0 - exp(-over / (1.0 - kneeTop))); // exponential shoulder: [0.8, inf) -> [0.8, 1)
    float3 rgb  = SpLinearToSrgb(c);
    rgb         = SpDither8(rgb, SpUvToPixel(e.uv, e.aspect, 1080.0));
    return float4(rgb, e.color.a);
}
