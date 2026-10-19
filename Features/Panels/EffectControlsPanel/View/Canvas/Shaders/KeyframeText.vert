#version 450
layout(location = 0) in vec2 v_local;
layout(location = 1) in vec4 i_rect;  // x, y, w, h in physical pixels (integer aligned)
layout(location = 2) in vec4 i_uv;    // u0, v0, u1, v1
layout(location = 3) in vec4 i_color;

layout(set = 0, binding = 0) uniform Uniforms {
    vec2 u_resolution;
    vec2 u_pad;
};

layout(location = 0) out vec2 f_uv;
layout(location = 1) out vec4 f_color;

void main() {
    vec2 pixel = i_rect.xy + v_local * i_rect.zw;
    vec2 ndc = (pixel / u_resolution) * 2.0 - 1.0;
    gl_Position = vec4(ndc.x, -ndc.y, 0.0, 1.0);
    f_uv = mix(i_uv.xy, i_uv.zw, v_local);
    f_color = i_color;
}
