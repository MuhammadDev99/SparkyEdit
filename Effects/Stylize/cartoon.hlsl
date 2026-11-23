// Cartoon: flatten fine detail, quantise the brightness into a few cel-shaded bands (colours stay vivid), then draw ink lines on top.
// sparky:object   <- marker: the effect also works on a 3D object (cube, sphere, imported model). The renderer draws the object alone into a transparent canvas sized picture and runs this on it:
//                    e.uv is then 0..1 over the whole CANVAS, transparent where the object is not, so the Outline Shape line has the whole canvas as room. Put it on an adjustment layer to toon a whole scene.
// Contract: kPSEffectDecl in Native/SceneRenderer/Shaders/LayerShaders.h. e.color = the layer so far, Fetch(uv) = this effect's input picture (the result of the effects before it), e.values = the params below in order.
//
// values  : x Color Levels (2..12 tone bands)   y Shade Softness (% of the band edge that is blended; 0 = hard cel edge)   z Flatten Detail (px at 1080p)   w Saturation (%)
// values2 : Line Color (linear RGBA, alpha = line opacity)
// values3 : x Line Width (px at 1080p)   y Line Detail (% how faint a change of brightness still draws an inner line; 0 = no inner lines)   z Outline Shape (0 / 1)   w Darkest Shade (% brightness of the darkest band)
// values4 : x Keep Detail (% of the fine brightness texture that is laid back over the flat bands)
//           (values4.w is the master strength: the wrapper around this function handles it and the effect's mask)
//
// Fixed cost: 12 taps of an edge-preserving smoothing + 8 taps of a Sobel filter (brightness for inner lines, alpha for the silhouette). Outer lines on a flat clip need a transparent margin in the picture
// (the line is drawn inside the picture's own rectangle); on a 3D object the whole canvas is margin.
// Derivatives (fwidth) are taken before anything can branch away.

float CtLum(float3 c) { return dot(c, float3(0.2126, 0.7152, 0.0722)); }

float4 CtOver(float4 top, float4 bottom)
{
    float a = top.a + bottom.a * (1.0 - top.a);
    float3 c = (top.rgb * top.a + bottom.rgb * bottom.a * (1.0 - top.a)) / max(a, 0.00001);
    return float4(a > 0.00001 ? c : float3(0, 0, 0), a);
}

// brightness of a neighbour; a transparent neighbour (the empty canvas around an object) takes the brightness of the centre, so the object's edge is not an "inner" line (the silhouette does that)
float CtNb(float4 s, float centre) { return s.a > 0.05 ? CtLum(s.rgb) : centre; }

float4 Effect(EffectInput e)
{
    float4 c = e.color;

    float levels  = max(2.0, floor(e.values.x + 0.5));
    float soft    = saturate(e.values.y / 100.0) * 0.5;
    float flatR   = max(e.values.z, 0.0) / 1080.0;                    // smoothing radius, in picture heights
    float sat     = max(e.values.w, 0.0) / 100.0;
    float4 inkCol = e.values2;
    float lw      = max(e.values3.x, 0.0) / 1080.0;                   // total line width, in picture heights
    float detail  = saturate(e.values3.y / 100.0);
    float silOn   = e.values3.z > 0.5 ? 1.0 : 0.0;
    float darkest = saturate(e.values3.w / 100.0);
    float keep    = saturate(e.values4.x / 100.0);

    // 1. Flatten: an edge preserving average (Vogel disc, taps weighted by alpha and by how close their colour is), so texture melts but real edges stay
    float3 acc = c.rgb * c.a;
    float wsum = c.a;
    for (int k = 0; k < 12; k++)
    {
        float ang = (float)k * 2.39996323;
        float rad = flatR * sqrt(((float)k + 0.5) / 12.0);
        float2 o = float2(cos(ang) / e.aspect, sin(ang)) * rad;
        float4 s = Fetch(saturate(e.uv + o));
        float3 dc = s.rgb - c.rgb;
        float w = s.a * exp(-dot(dc, dc) / 0.02);
        acc += s.rgb * w;
        wsum += w;
    }
    float3 sm = acc / max(wsum, 0.0001);

    // 2. Cel shading: the brightness is snapped to `levels` bands (a smooth step at each band edge, never thinner than one pixel); the colour keeps its hue and gets the Saturation boost
    float L  = CtLum(sm);
    float x  = L * levels;
    float fw = max(fwidth(x), 0.0001);
    float sw = min(max(soft, fw * 0.75), 0.5);
    float q  = (floor(x) + smoothstep(0.5 - sw, 0.5 + sw, frac(x))) / levels;
    q = lerp(darkest, 1.0, q);
    float3 rgb = saturate(q + (sm - L) * sat + (CtLum(c.rgb) - L) * keep);   // + the fine texture the smoothing removed

    // 3. Ink: a Sobel filter on the brightness (inner lines) and on the alpha (the outline of the shape)
    float  d  = max(lw * 0.5, 0.5 / 1080.0);
    float2 o2 = float2(d / e.aspect, d);
    float4 tl = Fetch(saturate(e.uv + float2(-o2.x, -o2.y)));
    float4 tt = Fetch(saturate(e.uv + float2(0.0,   -o2.y)));
    float4 tr = Fetch(saturate(e.uv + float2( o2.x, -o2.y)));
    float4 ll = Fetch(saturate(e.uv + float2(-o2.x, 0.0)));
    float4 rr = Fetch(saturate(e.uv + float2( o2.x, 0.0)));
    float4 bl = Fetch(saturate(e.uv + float2(-o2.x,  o2.y)));
    float4 bb = Fetch(saturate(e.uv + float2(0.0,    o2.y)));
    float4 br = Fetch(saturate(e.uv + float2( o2.x,  o2.y)));

    float lx = L;   // brightness of the centre, used for transparent neighbours
    float gx = -CtNb(tl, lx) - 2.0 * CtNb(ll, lx) - CtNb(bl, lx) + CtNb(tr, lx) + 2.0 * CtNb(rr, lx) + CtNb(br, lx);
    float gy = -CtNb(tl, lx) - 2.0 * CtNb(tt, lx) - CtNb(tr, lx) + CtNb(bl, lx) + 2.0 * CtNb(bb, lx) + CtNb(br, lx);
    float g  = length(float2(gx, gy)) * 0.25;
    float th = lerp(0.30, 0.04, detail);
    float inner = smoothstep(th, th * 1.5 + 0.01, g) * step(0.001, detail) * c.a;

    float ax = -tl.a - 2.0 * ll.a - bl.a + tr.a + 2.0 * rr.a + br.a;
    float ay = -tl.a - 2.0 * tt.a - tr.a + bl.a + 2.0 * bb.a + br.a;
    float ga = length(float2(ax, ay)) * 0.25;
    float silhouette = smoothstep(0.08, 0.45, ga) * silOn;

    float ink = saturate(max(inner, silhouette)) * saturate(inkCol.a) * step(0.00001, lw);

    return CtOver(float4(inkCol.rgb, ink), float4(rgb, c.a));
}
