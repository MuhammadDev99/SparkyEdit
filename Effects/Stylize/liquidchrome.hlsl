// Liquid Chrome: Sobel bump-mapped refraction, studio softbox reflection, and Blinn-Phong specular.
// sparky:frame
//
// values  : x Bevel Depth (%)  y Smoothness (%)  z Chrome (%)  w Refraction (%)
// values2 : x Light Angle (deg)  y Specular (%)  z Env Tint (0..3)  w Mix (%)

float ChromeHeight(float2 uv)
{
    float4 c = Fetch(saturate(uv));
    return SpLuma(c.rgb) * c.a + c.a * 0.25;
}

float3 StudioEnv(float3 refl, int tintMode)
{
    float y = refl.y;
    float bands = sin(refl.x * 5.0 + refl.y * 7.0) * 0.5 + 0.5;
    float horizon = smoothstep(-0.25, 0.25, y);
    float studio = lerp(0.14, 0.96, horizon) * (0.7 + 0.3 * bands);
    float softbox = smoothstep(0.65, 0.92, refl.y) * 0.5;

    if (tintMode == 1) // Cyber Iridescent
    {
        float3 irid = 0.55 + 0.45 * cos(float3(0.0, 2.1, 4.2) + refl.x * 3.5 + refl.y * 2.5);
        return saturate(irid * (studio + softbox));
    }
    if (tintMode == 2) // Gold Melt
    {
        return saturate(float3(1.0, 0.78, 0.36) * (studio * 1.15) + softbox.xxx * 0.65);
    }
    if (tintMode == 3) // Ice Blue
    {
        return saturate(float3(0.55, 0.85, 1.0) * (studio * 1.1) + softbox.xxx * 0.75);
    }
    // Silver Studio
    return saturate((studio + softbox * 0.7).xxx);
}

float4 Effect(EffectInput e)
{
    float mixA = saturate(e.values2.w / 100.0);
    if (mixA < 0.002 || e.color.a < 0.001)
        return e.color;

    float depth   = saturate(e.values.x / 100.0);
    float smoothP = clamp(e.values.y / 100.0, 0.05, 1.0);
    float chrome  = saturate(e.values.z / 100.0);
    float refr    = e.values.w / 100.0;
    float lAng    = radians(e.values2.x);
    float specAmt = max(e.values2.y / 100.0, 0.0);
    int   envTint = (int)(e.values2.z + 0.5);

    float2 texel = float2(1.0, e.aspect) * (0.0015 + smoothP * 0.0065);

    float tl = ChromeHeight(e.uv + float2(-texel.x, -texel.y));
    float tc = ChromeHeight(e.uv + float2(0.0,      -texel.y));
    float tr = ChromeHeight(e.uv + float2( texel.x, -texel.y));
    float ml = ChromeHeight(e.uv + float2(-texel.x,  0.0));
    float mr = ChromeHeight(e.uv + float2( texel.x,  0.0));
    float bl = ChromeHeight(e.uv + float2(-texel.x,  texel.y));
    float bc = ChromeHeight(e.uv + float2(0.0,       texel.y));
    float br = ChromeHeight(e.uv + float2( texel.x,  texel.y));

    float gx = (tr + 2.0 * mr + br) - (tl + 2.0 * ml + bl);
    float gy = (bl + 2.0 * bc + br) - (tl + 2.0 * tc + tr);

    float  bumpScale = 0.5 + depth * 5.0;
    float3 N = normalize(float3(-gx * bumpScale, -gy * bumpScale, 1.0));
    float3 V = float3(0.0, 0.0, 1.0);
    float3 L = normalize(float3(cos(lAng), -sin(lAng), 0.72));
    float3 H = normalize(L + V);

    // Refracted RGB sampling
    float2 rOff = N.xy * (refr * 0.035);
    float4 sr = Fetch(saturate(e.uv + rOff * 1.15));
    float4 sg = Fetch(saturate(e.uv + rOff));
    float4 sb = Fetch(saturate(e.uv + rOff * 0.85));
    float3 refrCol = float3(sr.r, sg.g, sb.b);

    float3 R       = reflect(-V, N);
    float3 envCol  = StudioEnv(R, envTint);
    float  fresnel = pow(1.0 - saturate(dot(N, V)), 3.0);
    float  spec    = pow(saturate(dot(N, H)), 24.0) * specAmt;
    float  diff    = saturate(dot(N, L)) * 0.35 + 0.65;

    float3 outRgb = lerp(refrCol * diff, envCol, chrome * (0.45 + 0.55 * fresnel));
    outRgb += spec.xxx * 0.85 + fresnel * envCol * 0.35 * chrome;

    return float4(lerp(e.color.rgb, saturate(outRgb), mixA), e.color.a);
}
