#version 450
// Rect / line / marker instances. Everything arrives in physical pixels, already placed (see VeldridKeyframeRenderer).
layout(location = 0) in vec2 v_local;
layout(location = 1) in vec4 i_geom;
layout(location = 2) in vec4 i_fill;
layout(location = 3) in vec4 i_stroke;
layout(location = 4) in vec4 i_style;
layout(location = 5) in vec4 i_extra; // x: kind (0 rect, 1 line butt, 2 line round, 3 diamond, 4 square, 5 circle)

layout(set = 0, binding = 0) uniform Uniforms {
    vec2 u_resolution;
    vec2 u_pad;
};

layout(location = 0) out vec2 f_p;
layout(location = 1) out vec4 f_fill;
layout(location = 2) out vec4 f_stroke;
layout(location = 3) out vec4 f_style;
layout(location = 4) out vec4 f_shape; // x: kind, yz: half extents (rect: half size, line: half length + half width, marker: radius)

void main() {
    int kind = int(i_extra.x + 0.5);
    const float PAD = 1.5; // room for the antialiased edge

    vec2 center;
    vec2 halfSize;
    mat2 rot = mat2(1.0);

    if (kind == 0) {
        halfSize = i_geom.zw * 0.5;
        center = i_geom.xy + halfSize;
    } else if (kind <= 2) {
        vec2 d = i_geom.zw - i_geom.xy;
        float len = length(d);
        vec2 dir = len > 0.0001 ? d / len : vec2(1.0, 0.0);
        center = (i_geom.xy + i_geom.zw) * 0.5;
        halfSize = vec2(len * 0.5, i_style.x * 0.5);
        rot = mat2(dir, vec2(-dir.y, dir.x));
    } else {
        center = i_geom.xy;
        halfSize = vec2(i_geom.z);
    }

    float roundExtra = (kind == 2) ? halfSize.y : 0.0; // round caps stick out past the end points
    vec2 quadHalf = halfSize + vec2(PAD + roundExtra, PAD);
    vec2 lp = (v_local * 2.0 - 1.0) * quadHalf;
    vec2 pixel = center + rot * lp;

    vec2 ndc = (pixel / u_resolution) * 2.0 - 1.0;
    gl_Position = vec4(ndc.x, -ndc.y, 0.0, 1.0);

    f_p = lp;
    f_fill = i_fill;
    f_stroke = i_stroke;
    f_style = i_style;
    f_shape = vec4(float(kind), halfSize, 0.0);
}
