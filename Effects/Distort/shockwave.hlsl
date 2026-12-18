// Shockwave: expanding circular refraction ring with chromatic split and rim glow.
// sparky:frame
//
// values  : x Progress (%)  y Strength (%)  z Ring Width (%)  w Chromatic (%)
// values2 : xy Centre (uv)  z Glow (%)  w Ripples

float4 Effect(EffectInput e)
{
    float prog     = saturate(e.values.x / 100.0);
    float strength = e.values.y / 100.0;
    float glowAmt  = max(e.values2.z / 100.0, 0.0);

    if (abs(strength) < 0.002 && glowAmt < 0.002)
        return e.color;

    float  width   = max(e.values.z / 100.0, 0.02) * 0.45;
    float  chroma  = saturate(e.values.w / 100.0) * 0.35;
    float2 ctr     = e.values2.xy;
    float  ripples = clamp(e.values2.w, 1.0, 5.0);

    float2 p   = (e.uv - ctr) * float2(e.aspect, 1.0);
    float  r   = length(p);
    float2 dir = r > 1e-5 ? p / r : float2(0.0, 0.0);

    float R    = prog * max(e.aspect, 1.0) * 0.95;
    float dist = r - R;
    float env  = exp(-(dist * dist) / max(width * width * 0.35, 1e-4));
    float wave = sin((dist / max(width, 0.02)) * 3.14159265 * ripples) * env;

    // Fade out gently at very end of progress
    float life = 1.0 - smoothstep(0.85, 1.0, prog);
    float disp = wave * strength * 0.08 * life;
    float2 offset = (dir * disp) / float2(e.aspect, 1.0);

    float4 col;
    if (chroma > 0.001)
    {
        float4 sr = Fetch(saturate(e.uv + offset * (1.0 + chroma)));
        float4 sg = Fetch(saturate(e.uv + offset));
        float4 sb = Fetch(saturate(e.uv + offset * (1.0 - chroma)));
        col = float4(sr.r, sg.g, sb.b, sg.a);
    }
    else
    {
        col = Fetch(saturate(e.uv + offset));
    }

    float rim = max(wave, 0.0) * env * glowAmt * 0.45 * life;
    col.rgb = saturate(col.rgb + rim.xxx);
    return col;
}
