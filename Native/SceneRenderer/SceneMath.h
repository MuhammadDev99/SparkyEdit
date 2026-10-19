// SceneMath.h: tiny row-major 4x4 helpers shared by SceneRenderer.cpp and ShadowSystem.cpp (System.Numerics convention, row vectors).
#pragma once
#include <cmath>

struct Mat4
{
    float m[16];
};

inline Mat4 Mul(const Mat4& a, const Mat4& b) // a * b with row vectors: apply a first, then b
{
    Mat4 r{};
    for (int i = 0; i < 4; ++i)
        for (int j = 0; j < 4; ++j)
        {
            float s = 0;
            for (int k = 0; k < 4; ++k)
                s += a.m[i * 4 + k] * b.m[k * 4 + j];
            r.m[i * 4 + j] = s;
        }
    return r;
}

inline Mat4 Scale(float x, float y, float z)
{
    Mat4 r{};
    r.m[0] = x; r.m[5] = y; r.m[10] = z; r.m[15] = 1;
    return r;
}

inline Mat4 Identity()
{
    Mat4 r{};
    r.m[0] = r.m[5] = r.m[10] = r.m[15] = 1.f;
    return r;
}

// Inverse transpose of the upper 3x3 (row-vector convention: normal' = normal * N). Rows of N are cross products of the other two rows / det.
inline Mat4 NormalMatrix(const Mat4& w)
{
    const float* m = w.m;
    const float r0[3] = {m[0], m[1], m[2]}, r1[3] = {m[4], m[5], m[6]}, r2[3] = {m[8], m[9], m[10]};
    auto cross = [](const float* a, const float* b, float* o) {
        o[0] = a[1] * b[2] - a[2] * b[1];
        o[1] = a[2] * b[0] - a[0] * b[2];
        o[2] = a[0] * b[1] - a[1] * b[0];
    };
    float c0[3], c1[3], c2[3];
    cross(r1, r2, c0);
    cross(r2, r0, c1);
    cross(r0, r1, c2);
    const float det = r0[0] * c0[0] + r0[1] * c0[1] + r0[2] * c0[2];
    if (std::fabs(det) < 1e-12f)
        return Identity();
    const float k = 1.f / det;
    Mat4 n = Identity();
    for (int i = 0; i < 3; ++i)
    {
        n.m[0 + i] = c0[i] * k;
        n.m[4 + i] = c1[i] * k;
        n.m[8 + i] = c2[i] * k;
    }
    return n;
}

// Right handed look-at, row-vector convention (same as System.Numerics.Matrix4x4.CreateLookAt): world -> view, the camera looks down -Z.
inline Mat4 LookAt(const float* eye, const float* target, const float* upHint)
{
    auto sub   = [](const float* a, const float* b, float* o) { o[0] = a[0] - b[0]; o[1] = a[1] - b[1]; o[2] = a[2] - b[2]; };
    auto cross = [](const float* a, const float* b, float* o) {
        o[0] = a[1] * b[2] - a[2] * b[1];
        o[1] = a[2] * b[0] - a[0] * b[2];
        o[2] = a[0] * b[1] - a[1] * b[0];
    };
    auto norm = [](float* v) {
        const float l = std::sqrt(v[0] * v[0] + v[1] * v[1] + v[2] * v[2]);
        if (l > 1e-12f)
            for (int i = 0; i < 3; ++i)
                v[i] /= l;
    };
    auto dot = [](const float* a, const float* b) { return a[0] * b[0] + a[1] * b[1] + a[2] * b[2]; };

    float z[3], x[3], y[3];
    sub(eye, target, z);
    norm(z);
    cross(upHint, z, x);
    norm(x);
    cross(z, x, y);

    Mat4 r = Identity();
    r.m[0] = x[0]; r.m[1] = y[0]; r.m[2]  = z[0];
    r.m[4] = x[1]; r.m[5] = y[1]; r.m[6]  = z[1];
    r.m[8] = x[2]; r.m[9] = y[2]; r.m[10] = z[2];
    r.m[12] = -dot(x, eye);
    r.m[13] = -dot(y, eye);
    r.m[14] = -dot(z, eye);
    return r;
}

