#version 450
layout(location = 0) in vec2 f_p;
layout(location = 1) in vec4 f_fill;
layout(location = 2) in vec4 f_stroke;
layout(location = 3) in vec4 f_style; // rect / marker: x border width, y corner radius.  line: x width, y dash, z gap, w dash phase
layout(location = 4) in vec4 f_shape;

layout(location = 0) out vec4 outColor;

float sdBox(vec2 p, vec2 b, float r) {
    vec2 q = abs(p) - b + r;
    return length(max(q, 0.0)) + min(max(q.x, q.y), 0.0) - r;
}

void main() {
    int kind = int(f_shape.x + 0.5);
    float d = 0.0;
    float borderW = 0.0;
    float dashCov = 1.0;

    if (kind == 0) {
        vec2 h = f_shape.yz;
        d = sdBox(f_p, h, min(f_style.y, min(h.x, h.y)));
        borderW = f_style.x;
    } else if (kind <= 2) {
        vec2 h = f_shape.yz;
        if (kind == 2) {
            d = length(vec2(max(abs(f_p.x) - h.x, 0.0), f_p.y)) - h.y;
        } else {
            vec2 q = abs(f_p) - h;
            d = length(max(q, 0.0)) + min(max(q.x, q.y), 0.0);
        }
        if (f_style.y > 0.0) {
            float period = f_style.y + f_style.z;
            float t = f_p.x + h.x + f_style.w;
            float m = mod(t, period);
            dashCov = m <= f_style.y ? clamp(min(m, f_style.y - m) + 0.5, 0.0, 1.0) : 0.0;
        }
    } else if (kind == 3) {
        d = (abs(f_p.x) + abs(f_p.y) - f_shape.y) * 0.70710678;
        borderW = f_style.x;
    } else if (kind == 4) {
        d = sdBox(f_p, vec2(f_shape.y * 0.82), f_style.y);
        borderW = f_style.x;
    } else {
        d = length(f_p) - f_shape.y;
        borderW = f_style.x;
    }

    float outer = clamp(0.5 - d, 0.0, 1.0);
    float inner = borderW > 0.0 ? clamp(0.5 - (d + borderW), 0.0, 1.0) : outer;
    float aFill = f_fill.a * inner;
    float aStroke = f_stroke.a * (outer - inner);
    float a = (aFill + aStroke) * dashCov;
    if (a <= 0.002)
        discard;

    vec3 rgb = (f_fill.rgb * aFill + f_stroke.rgb * aStroke) / max(aFill + aStroke, 0.00001);
    outColor = vec4(rgb, a);
}
