// Optical Starburst: 4-, 6-, or 8-point diffraction spikes with spectral dispersion.
// values : xyzw Tint
// values2: x Points (0=4pt, 1=6pt, 2=8pt)   y Threshold (%)   z Length (%)   w Intensity (%)
// values3: x Angle (deg)   y Rainbow (%)
// sparky:multipass
// sparky:linear

float3 StarLin(float3 rgb) { return SpSrgbToLinear(max(rgb, 0.0)); }

float4 Bright(EffectInput e)
{
    float2 h = 0.5 * PassTexel();
    float3 a = StarLin(FetchPremul(e.uv + float2(-h.x, -h.y)).rgb);
    float3 b = StarLin(FetchPremul(e.uv + float2( h.x, -h.y)).rgb);
    float3 c = StarLin(FetchPremul(e.uv + float2(-h.x,  h.y)).rgb);
    float3 d = StarLin(FetchPremul(e.uv + float2( h.x,  h.y)).rgb);
    float wa = SpKarisWeight(a), wb = SpKarisWeight(b), wc = SpKarisWeight(c), wd = SpKarisWeight(d);
    float3 m = (a * wa + b * wb + c * wc + d * wd) / (wa + wb + wc + wd);

    float thr = e.values2.y / 100.0;
    float br = max(m.r, max(m.g, m.b));
    float knee = max(thr * 0.3, 0.01);
    float soft = clamp(br - thr + knee, 0.0, 2.0 * knee);
    soft = soft * soft / (4.0 * knee);
    float k = max(soft, br - thr) / max(br, 1e-4);
    return float4(m * k, 1.0);
}

float3 GatherAxis(float2 uv, float2 dir, float lenFrac, float rainbow, float aspect)
{
    float2 stepUv = dir * float2(1.0 / max(aspect, 0.1), 1.0) * (lenFrac * 0.012);
    float3 sum = float3(0.0, 0.0, 0.0);

    [unroll] for (int i = -10; i <= 10; i++)
    {
        float fi = (float)i;
        float dist = abs(fi) / 10.0;
        float w = exp(-dist * 2.6);
        float3 s = Fetch(uv + stepUv * fi).rgb;
        float3 disp = lerp(float3(1.0, 1.0, 1.0), SpPalette(dist * 1.4, float3(0.7, 0.7, 0.7), float3(0.4, 0.4, 0.4), float3(1.0, 1.0, 1.0), float3(0.0, 0.33, 0.67)), rainbow);
        sum += s * disp * w;
    }
    return sum * 0.16;
}

float4 StreakA(EffectInput e)
{
    int pts = clamp((int)(e.values2.x + 0.5), 0, 2);
    float ang = radians(e.values3.x);
    float lenF = e.values2.z / 100.0;
    float rain = saturate(e.values3.y / 100.0);

    float2 d0 = float2(cos(ang), sin(ang));
    float2 d1 = float2(cos(ang + 1.5707963), sin(ang + 1.5707963));
    float3 c = GatherAxis(e.uv, d0, lenF, rain, e.aspect) + GatherAxis(e.uv, d1, lenF, rain, e.aspect);

    if (pts == 1)
    {
        float2 d2 = float2(cos(ang + 1.0471975), sin(ang + 1.0471975));
        c = GatherAxis(e.uv, d0, lenF, rain, e.aspect) + GatherAxis(e.uv, d2, lenF, rain, e.aspect);
    }
    return float4(c, 1.0);
}

float4 StreakB(EffectInput e)
{
    int pts = clamp((int)(e.values2.x + 0.5), 0, 2);
    float ang = radians(e.values3.x);
    float lenF = e.values2.z / 100.0;
    float rain = saturate(e.values3.y / 100.0);

    if (pts == 0)
        return float4(0.0, 0.0, 0.0, 1.0);

    if (pts == 1)
    {
        float2 d3 = float2(cos(ang + 2.0943951), sin(ang + 2.0943951));
        return float4(GatherAxis(e.uv, d3, lenF, rain, e.aspect), 1.0);
    }

    float2 d2 = float2(cos(ang + 0.7853981), sin(ang + 0.7853981));
    float2 d3 = float2(cos(ang + 2.3561945), sin(ang + 2.3561945));
    return float4(GatherAxis(e.uv, d2, lenF, rain, e.aspect) + GatherAxis(e.uv, d3, lenF, rain, e.aspect), 1.0);
}

float4 Final(EffectInput e)
{
    float3 spikes = (FetchPass(SPARKY_PASS_STREAKA, e.uv).rgb + FetchPass(SPARKY_PASS_STREAKB, e.uv).rgb);
    spikes *= (e.values2.w / 100.0) * e.values.rgb;

    float3 lin = StarLin(e.color.rgb) + spikes * e.color.a;
    const float shoulder = 0.8;
    float3 over = max(lin - shoulder, 0.0);
    lin = min(lin, shoulder) + (1.0 - shoulder) * (1.0 - exp(-over / (1.0 - shoulder)));

    float3 rgb = SpLinearToSrgb(saturate(lin));
    rgb = SpDither8(rgb, SpUvToPixel(e.uv, e.aspect, 1080.0));
    return float4(rgb, e.color.a);
}
