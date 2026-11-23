// Heat Distort: the picture shimmers like air above hot tarmac or an engine. The offset is a divergence free curl-noise flow (SparkyStd: SpCentered, SpCurl) that drifts upwards over time,
// so the picture swirls instead of wobbling sideways like a sine wave. "Rise" makes the haze strongest at the bottom of the picture, like heat coming off the ground.
// Calls Fetch with other positions, so it is a pass head (one pass over the picture).
// Parameters (see heatdistort.speffect): values.x = Amount % of the picture height, .y = Scale, .z = Speed, .w = Rise %.

float4 Effect(EffectInput e)
{
    float amount = e.values.x / 100.0;
    float scale  = max(e.values.y, 0.1);
    float speed  = e.values.z;
    float rise   = saturate(e.values.w / 100.0);

    float2 p = SpCentered(e.uv, e.aspect) * scale;
    p.y += e.time * speed * 0.8;                                  // y is down: a growing y moves the pattern UP the screen
    float2 flow = SpCurl(p, e.time * speed * 0.3);

    float weight = lerp(1.0, e.uv.y, rise);                       // 1 at the bottom edge (uv.y = 1), 0 at the top when Rise is 100 %
    float2 uv = e.uv + flow * amount * weight / float2(e.aspect, 1.0);   // flow is in aspect corrected units: divide x by the aspect to get uv
    return Fetch(saturate(uv));
}
