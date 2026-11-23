// sparky:cuts    <- marker: this effect turns parts of the picture transparent; on a 3D object its depth must not stay in the scene where the picture was cut away (see isoOwnDepthWanted in Native/SceneRenderer/Frame/RenderCanvas.cpp)
// sparky:frame   <- marker: on a 3D object / 3D particles this effect sees the object's on-screen bounding rectangle as its picture (uv 0..1), not the whole canvas
// Crop: the picture is cut at the left / top / right / bottom (% of the picture's width / height). Without Zoom the cut-away part turns transparent (a feather
// softens the new edge); with Zoom the remaining part is stretched over the whole frame.
// Contract: kPSEffectDecl in Native/SceneRenderer/Shaders/LayerShaders.h. e.color = the layer so far, Fetch(uv) = this effect's input picture (the result of the effects before it), e.values = the params below in order.
//
// values = left, top, right, bottom (%); values2: x Feather (% of the picture height), y Zoom (0 / 1).
// Zoom samples its input picture (like Mirror does): a pass of its own, so the stretched picture shows what the effects before Crop made.

float4 Effect(EffectInput e)
{
    float x0 = saturate(e.values.x / 100.0);
    float y0 = saturate(e.values.y / 100.0);
    float x1 = 1.0 - saturate(e.values.z / 100.0);
    float y1 = 1.0 - saturate(e.values.w / 100.0);

    if (e.values2.y > 0.5)
    {
        // nothing left to show: the whole frame is the (single) edge row / column of what remains
        float2 uv = float2(lerp(x0, max(x0, x1), e.uv.x), lerp(y0, max(y0, y1), e.uv.y));
        return Fetch(saturate(uv));
    }

    // distance (in picture-height units, so the feather is the same all round) from the pixel to the nearest cut: > 0 inside the rectangle that stays
    float dx = min(e.uv.x - x0, x1 - e.uv.x) * e.aspect;
    float dy = min(e.uv.y - y0, y1 - e.uv.y);
    float d = min(dx, dy);

    float feather = e.values2.x / 100.0;
    float w = max(feather, max(fwidth(d), 0.00001));     // at least one pixel wide: the cut is anti-aliased
    float m = smoothstep(-0.5 * w, 0.5 * w, d);
    return float4(e.color.rgb, e.color.a * m);
}
