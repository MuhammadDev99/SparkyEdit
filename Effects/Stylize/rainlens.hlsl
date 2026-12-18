// Rain on Lens: procedural water droplets, sliding trails, mini-refraction, and lens fog.
// values : x Amount (%)   y Drop Size (%)   z Speed (%)   w Refraction (%)
// values2: x Fog (%)      y Trails (%)      z Specular (%)   w Seed
// sparky:frame

float2 RainLayer(float2 uv, float scale, float t, float seed, float amount, float trailAmt, out float trailMask)
{
    float2 st = uv * float2(scale, scale * 0.55);
    float2 id = floor(st);
    float2 f  = frac(st) - 0.5;

    float h1 = SpHash12(id + seed);
    float h2 = SpHash12(id * 1.7 + seed + 19.3);

    float active = step(1.0 - amount, h1);
    float dropT  = t * (0.65 + 0.55 * h2) + h1 * 6.283;
    float ySlide = frac(dropT * 0.25) - 0.5;
    float wiggle = sin(uv.y * 18.0 + h2 * 10.0) * 0.08 * (h1 - 0.5);

    float2 dropPos = float2((h2 - 0.5) * 0.55 + wiggle, ySlide * 0.85);
    float2 dVec    = f - dropPos;
    float  r       = lerp(0.11, 0.24, h1);
    float  d       = length(dVec * float2(1.0, 0.82));
    float  dropMask = active * (1.0 - smoothstep(r * 0.72, r, d));

    // Wipe trail above the sliding drop
    float inCol = 1.0 - smoothstep(r * 0.35, r * 0.75, abs(f.x - dropPos.x));
    float above = smoothstep(dropPos.y, dropPos.y - 0.05, f.y) * smoothstep(-0.55, dropPos.y, f.y);
    trailMask = active * trailAmt * inCol * above * 0.75;

    return dVec * dropMask * (-1.0 / max(r, 0.05));
}

float4 Effect(EffectInput e)
{
    float amount  = saturate(e.values.x / 100.0);
    float sizeMul = lerp(18.0, 6.5, saturate((e.values.y - 15.0) / 85.0));
    float t       = e.time * (e.values.z / 100.0);
    float refr    = (e.values.w / 100.0) * 0.055;
    float fogAmt  = saturate(e.values2.x / 100.0);
    float trAmt   = saturate(e.values2.y / 100.0);
    float specAmt = saturate(e.values2.z / 100.0);
    float seed    = e.values2.w;

    float2 p = float2(e.uv.x * e.aspect, e.uv.y);

    float tr1 = 0.0, tr2 = 0.0;
    float2 n1 = RainLayer(p, sizeMul,        t,        seed,        amount,        trAmt, tr1);
    float2 n2 = RainLayer(p + float2(0.37, 0.19), sizeMul * 1.65, t * 0.8, seed + 7.1, amount * 0.9, trAmt, tr2);

    // Static fine micro-droplets
    float2 mp = p * sizeMul * 3.4;
    float2 mid = floor(mp);
    float2 mf  = frac(mp) - 0.5;
    float  mh  = SpHash12(mid + seed + 33.7);
    float2 mOff = (SpHash22(mid + seed) - 0.5) * 0.45;
    float  md  = length(mf - mOff);
    float  mMask = step(1.0 - amount * 0.85, mh) * (1.0 - smoothstep(0.08, 0.17, md));
    float2 n3  = -(mf - mOff) * mMask * 2.5;

    float2 normal = n1 + n2 * 0.8 + n3 * 0.45;
    float  dropCoverage = saturate(length(normal) * 1.4 + tr1 + tr2);

    float2 sampleUv = saturate(e.uv + normal * refr * float2(1.0 / max(e.aspect, 0.1), 1.0));
    float3 sharpCol = Fetch(sampleUv).rgb;

    float3 outCol = sharpCol;
    if (fogAmt > 0.001)
    {
        float2 b = float2(0.0045 / max(e.aspect, 0.1), 0.0045);
        float3 blurCol = (
            Fetch(saturate(sampleUv + float2(-b.x, -b.y))).rgb +
            Fetch(saturate(sampleUv + float2( b.x, -b.y))).rgb +
            Fetch(saturate(sampleUv + float2(-b.x,  b.y))).rgb +
            Fetch(saturate(sampleUv + float2( b.x,  b.y))).rgb
        ) * 0.25;
        float fogMask = fogAmt * (1.0 - saturate(dropCoverage));
        outCol = lerp(sharpCol, lerp(blurCol, float3(0.78, 0.82, 0.86), 0.12), fogMask);
    }

    float rim = saturate(dot(normalize(float3(normal, 0.5)), normalize(float3(-0.6, -0.7, 0.4))));
    float spec = pow(rim, 8.0) * saturate(length(normal)) * specAmt * 0.85;
    outCol = saturate(outCol + spec);

    return float4(outCol, e.color.a);
}
