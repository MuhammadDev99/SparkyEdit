#version 450
layout(location = 0) in vec2 v_pos;   // physical pixels
layout(location = 1) in vec4 v_color;

layout(set = 0, binding = 0) uniform Uniforms {
    vec2 u_resolution;
    vec2 u_pad;
};

layout(location = 0) out vec4 f_color;

void main() {
    vec2 ndc = (v_pos / u_resolution) * 2.0 - 1.0;
    gl_Position = vec4(ndc.x, -ndc.y, 0.0, 1.0);
    f_color = v_color;
}
