// Page Turn: analytic 3D cylinder page-curl projection with cast shadow & backface.
// sparky:frame
//
// values  : x Fold Progress (%)  y Fold Angle (deg)  z Curl Radius (%)  w Back Opacity (%)
// values2 : x Shadow (%)  y Specular (%)  z Back Tint (0=Mirror, 1=White, 2=Dark)  w Corner (0..3)

float4 SampleBackface(float2 uv, float backOp, int tintMode, float light, float spec)
{
    if (uv.x < 0.0 || uv.x > 1.0 || uv.y < 0.0 || uv.y > 1.0)
        return float4(0.0, 0.0, 0.0, 0.0);
    float4 c = Fetch(uv);
    float3 backRgb;
    if (tintMode == 1)
        backRgb = float3(0.92, 0.91, 0.89);
    else if (tintMode == 2)
        backRgb = float3(0.14, 0.15, 0.18);
    else
        backRgb = lerp(c.rgb * 0.82, float3(0.85, 0.85, 0.85), 0.18);

    backRgb = saturate(backRgb * light + spec.xxx * 0.55);
    return float4(backRgb, c.a * backOp);
}

float4 Effect(EffectInput e)
{
    float prog = saturate(e.values.x / 100.0);
    if (prog < 0.001)
        return e.color;

    float  angDeg   = e.values.y;
    float  R        = clamp(e.values.z / 100.0, 0.02, 0.35);
    float  backOp   = saturate(e.values.w / 100.0);
    float  shadAmt  = saturate(e.values2.x / 100.0);
    float  specAmt  = max(e.values2.y / 100.0, 0.0);
    int    tintMode = (int)(e.values2.z + 0.5);
    int    corner   = (int)(e.values2.w + 0.5);

    // Corner selects base fold direction offset
    float baseAng = radians(angDeg);
    if (corner == 1) baseAng = -baseAng;
    else if (corner == 2) baseAng = 3.14159265 - baseAng;
    else if (corner == 3) baseAng = 3.14159265 + baseAng;

    float2 n   = normalize(float2(cos(baseAng), sin(baseAng)));
    float2 ctr = float2(0.5, 0.5);

    // Project all 4 corners onto fold normal to find sweep range
    float maxP = 0.5 * (abs(n.x) + abs(n.y));
    float foldLine = lerp(maxP + R * 0.5, -maxP - R * 1.5, prog);

    float  d = dot(e.uv - ctr, n) - foldLine;
    float  piR = 3.14159265 * R;

    // 1. Flat unpeeled page (d < 0)
    if (d < 0.0)
    {
        float shadow = 1.0 - shadAmt * 0.55 * exp(d / max(R * 1.3, 0.02));
        return float4(e.color.rgb * shadow, e.color.a);
    }

    // 2. Inside curl cylinder (0 <= d <= R)
    if (d <= R)
    {
        float theta = asin(clamp(d / R, -1.0, 1.0));
        // Backside of curl (closer to viewer)
        float  arcBack  = piR - R * theta;
        float2 uvBack   = e.uv + n * (arcBack - d);
        float  cylLight = 0.55 + 0.45 * cos(theta - 0.5);
        float  cylSpec  = pow(max(cos(theta - 0.4), 0.0), 18.0) * specAmt;
        float4 backCol  = SampleBackface(uvBack, backOp, tintMode, cylLight, cylSpec);
        if (backCol.a > 0.01)
            return backCol;

        // Frontside of curl
        float  arcFront = R * theta;
        float2 uvFront  = e.uv + n * (arcFront - d);
        if (uvFront.x >= 0.0 && uvFront.x <= 1.0 && uvFront.y >= 0.0 && uvFront.y <= 1.0)
        {
            float4 fc = Fetch(uvFront);
            float  fLight = 0.65 + 0.35 * cos(theta);
            return float4(saturate(fc.rgb * fLight), fc.a);
        }
        return float4(0.0, 0.0, 0.0, 0.0);
    }

    // 3. Flattened peeled backface (d > R)
    float2 uvFlatBack = e.uv - n * (2.0 * d - piR);
    float4 flatCol    = SampleBackface(uvFlatBack, backOp, tintMode, 0.92, 0.0);
    if (flatCol.a > 0.01)
        return flatCol;

    // 4. Revealed transparent area underneath
    return float4(0.0, 0.0, 0.0, 0.0);
}
