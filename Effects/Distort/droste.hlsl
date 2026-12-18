// Droste Infinite Spiral: conformal log-polar self-similar recursion.
// values : x Inner Scale (%)   y Branches (1..4)   z Twist (%)   w Zoom Speed (%)
// values2: x Rotation (deg)    y Mix (%)
// sparky:frame

float4 Effect(EffectInput e)
{
    float r1 = clamp(e.values.x / 100.0, 0.12, 0.88);
    float r2 = 1.0;
    float branches = max(floor(e.values.y + 0.5), 1.0);
    float twist = e.values.z / 100.0;
    float zoomSpd = e.values.w / 100.0;
    float rot = radians(e.values2.x);
    float mixAmt = saturate(e.values2.y / 100.0);

    float2 p = SpRotate(SpCentered(e.uv, e.aspect), rot);
    float  r = max(length(p), 1e-5);
    float  theta = atan2(p.y, p.x);

    float  scaleRatio = log(r2 / r1);
    float  alpha = atan2(branches * scaleRatio, 6.2831853) * twist;
    float  cosA = cos(alpha), sinA = sin(alpha);

    float2 lp = float2(log(r), theta);
    // Rotate in log-polar space to form conformal spiral
    float2 spiral = float2(
        lp.x * cosA - lp.y * sinA,
        lp.x * sinA + lp.y * cosA
    ) / max(cosA, 0.25);

    spiral.x -= e.time * zoomSpd * scaleRatio;

    // Periodic tiling in log-radius so every ring maps into [r1, r2]
    float tiledLogR = SpMod(spiral.x - log(r1), scaleRatio) + log(r1);
    float mappedR = exp(tiledLogR) * 0.5;
    float mappedAng = spiral.y * branches;

    float2 outP = float2(cos(mappedAng), sin(mappedAng)) * mappedR;
    float2 outUv = SpUncentered(outP, e.aspect);
    // Smooth mirror-wrap near edges to avoid hard seams
    outUv = abs(frac(outUv * 0.5) * 2.0 - 1.0);

    float3 col = Fetch(saturate(outUv)).rgb;
    return float4(lerp(e.color.rgb, col, mixAmt), e.color.a);
}
