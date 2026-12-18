// Lightning: branching electric arc between Start and End in linear HDR.
// sparky:pointwise
// sparky:frame
//
// values  : xy Start (uv)  zw End (uv)
// values2 : x Intensity (%)  y Thickness (%)  z Jaggedness (%)  w Speed (%)
// values3 : rgba Color
// values4 : x Branches (%)  y Mix (%)

float4 Effect(EffectInput e)
{
    float intensity = max(e.values2.x / 100.0, 0.0);
    if (intensity < 0.001)
        return e.color;

    float thick = max(e.values2.y / 100.0, 0.1) * 0.012;
    float jag   = max(e.values2.z / 100.0, 0.0) * 0.14;
    float spd   = max(e.values2.w / 100.0, 0.0) * 6.0;
    float brAmt = saturate(e.values4.x / 100.0);
    float mixA  = saturate(e.values4.y / 100.0);

    float2 p = SpCentered(e.uv, e.aspect);
    float2 a = SpCentered(e.values.xy, e.aspect);
    float2 b = SpCentered(e.values.zw, e.aspect);
    float2 ab = b - a;
    float  len = max(length(ab), 0.0001);
    float2 dir = ab / len;
    float2 nrm = float2(-dir.y, dir.x);

    float along = dot(p - a, dir);
    float t     = along / len;
    float perp  = dot(p - a, nrm);

    float env   = smoothstep(0.0, 0.06, t) * smoothstep(1.0, 0.94, t);
    float stepT = floor(e.time * spd);
    float n1    = SpFbm(float2(t * 7.5 + stepT * 1.37, stepT * 0.71), 4) - 0.5;
    float dMain = abs(perp - n1 * jag * env);

    float endMask = (t >= -0.02 && t <= 1.02) ? 1.0 : 0.0;
    float core    = exp(-dMain / max(thick * 0.35, 0.001)) * endMask;
    float halo    = exp(-dMain / max(thick * 2.8,  0.004)) * endMask;

    if (brAmt > 0.001)
    {
        float n2 = SpFbm(float2(t * 11.0 - stepT * 2.13, stepT * 1.19 + 4.3), 3) - 0.5;
        float dFork = abs(perp - (n1 * 0.6 + n2 * 1.35) * jag * env);
        float fMask = smoothstep(0.15, 0.5, t) * smoothstep(0.95, 0.65, t) * brAmt;
        core += exp(-dFork / max(thick * 0.22, 0.001)) * fMask * 0.6;
        halo += exp(-dFork / max(thick * 1.8,  0.003)) * fMask * 0.5;
    }

    float3 tintLin = SpSrgbToLinear(max(e.values3.rgb, 0.0));
    float3 boltLin = (tintLin * halo * 1.2 + float3(1.0, 0.98, 0.95) * core * 1.6) * intensity;

    float3 srcLin = SpSrgbToLinear(max(e.color.rgb, 0.0)) * mixA;
    float3 litLin = srcLin + boltLin;

    const float kneeTop = 0.8;
    float3 over = max(litLin - kneeTop, 0.0);
    litLin = min(litLin, kneeTop) + (1.0 - kneeTop) * (1.0 - exp(-over / (1.0 - kneeTop)));

    float3 rgb = SpDither8(SpLinearToSrgb(max(litLin, 0.0)), SpUvToPixel(e.uv, e.aspect, 1080.0));
    return float4(rgb, mixA > 0.001 ? e.color.a : saturate(halo + core));
}
