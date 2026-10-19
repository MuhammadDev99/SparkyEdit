#version 450
layout(location = 0) in vec2 f_uv;
layout(location = 1) in vec4 f_color;

layout(set = 0, binding = 1) uniform texture2D AtlasTex;
layout(set = 0, binding = 2) uniform sampler AtlasSamp;

layout(location = 0) out vec4 outColor;

void main() {
    float coverage = texture(sampler2D(AtlasTex, AtlasSamp), f_uv).r;
    float a = f_color.a * coverage;
    if (a <= 0.002)
        discard;
    outColor = vec4(f_color.rgb, a);
}
