// Tracker.cpp - the point tracker of VideoDecoder.dll. See Tracker.h for the idea and the call sequence.
// Plain C++17, no dependencies, no allocation after the first frame (all buffers are members and only grow).

#ifndef VIDEODECODER_EXPORTS
#define VIDEODECODER_EXPORTS
#endif
#include "Tracker.h"

#include <algorithm>
#include <cmath>
#include <cstdint>
#include <cstring>
#include <new>
#include <vector>

namespace {

// ------------------------------------------------------------------------------------------------ the window the host handed over

// 8-bit luma of a rectangle of the picture. All coordinates the tracker works with inside one call are WINDOW coordinates (picture minus origin).
struct Window {
    const uint8_t *p;
    int pitch, w, h;
    int ox, oy;                                   // picture position of the window's top left pixel
    inline float At(int x, int y) const
    {
        x = x < 0 ? 0 : (x >= w ? w - 1 : x);
        y = y < 0 ? 0 : (y >= h ? h - 1 : y);
        return (float)p[(size_t)y * pitch + x];
    }
};

// P x P pixels with the centre at (cx, cy) (sub-pixel), bilinear. The patch grid: pixel (i, j) sits at (cx + i - (P-1)/2, cy + j - (P-1)/2).
void SamplePatch(const Window &I, float cx, float cy, int P, float *out)
{
    const float half = (P - 1) * 0.5f;
    const float x0 = cx - half, y0 = cy - half;
    const int ix = (int)std::floor(x0), iy = (int)std::floor(y0);
    const float fx = x0 - ix, fy = y0 - iy;
    const float w00 = (1 - fx) * (1 - fy), w10 = fx * (1 - fy), w01 = (1 - fx) * fy, w11 = fx * fy;

    if (ix >= 0 && iy >= 0 && ix + P < I.w && iy + P < I.h) {
        // Inside: no clamping
        for (int j = 0; j < P; j++) {
            const uint8_t *r0 = I.p + (size_t)(iy + j) * I.pitch + ix;
            const uint8_t *r1 = r0 + I.pitch;
            float *o = out + j * P;
            for (int i = 0; i < P; i++)
                o[i] = w00 * r0[i] + w10 * r0[i + 1] + w01 * r1[i] + w11 * r1[i + 1];
        }
        return;
    }
    for (int j = 0; j < P; j++) {
        for (int i = 0; i < P; i++)
            out[j * P + i] = w00 * I.At(ix + i, iy + j) + w10 * I.At(ix + i + 1, iy + j)
                           + w01 * I.At(ix + i, iy + j + 1) + w11 * I.At(ix + i + 1, iy + j + 1);
    }
}

// ------------------------------------------------------------------------------------------------ a learned patch

struct Patch {
    int P = 0;
    std::vector<float> raw;       // the luma, P x P
    std::vector<float> zm;        // raw minus its mean
    std::vector<float> gx, gy;    // gradient of zm (central differences)
    double sd = 0;                // standard deviation of raw
    double iH00 = 0, iH01 = 0, iH11 = 0;   // inverse of the (weighted) Gauss-Newton matrix
    bool valid = false;

    void Set(const float *src, int size, const std::vector<float> &weight)
    {
        P = size;
        const int N = P * P;
        raw.assign(src, src + N);
        zm.resize(N); gx.resize(N); gy.resize(N);

        double m = 0;
        for (int k = 0; k < N; k++) m += src[k];
        m /= N;
        double v = 0;
        for (int k = 0; k < N; k++) { zm[k] = (float)(src[k] - m); v += (double)zm[k] * zm[k]; }
        sd = std::sqrt(v / N);

        for (int j = 0; j < P; j++) {
            const int jm = j > 0 ? j - 1 : 0, jp = j < P - 1 ? j + 1 : P - 1;
            for (int i = 0; i < P; i++) {
                const int im = i > 0 ? i - 1 : 0, ip = i < P - 1 ? i + 1 : P - 1;
                gx[j * P + i] = 0.5f * (zm[j * P + ip] - zm[j * P + im]) * (ip - im == 2 ? 1.0f : 2.0f);
                gy[j * P + i] = 0.5f * (zm[jp * P + i] - zm[jm * P + i]) * (jp - jm == 2 ? 1.0f : 2.0f);
            }
        }

        double h00 = 0, h01 = 0, h11 = 0;
        for (int k = 0; k < N; k++) {
            const double w = weight[k];
            h00 += w * gx[k] * gx[k];
            h01 += w * gx[k] * gy[k];
            h11 += w * gy[k] * gy[k];
        }
        // A little regularisation keeps a patch that is only an edge (aperture problem) from exploding along the edge
        const double lambda = 1e-3 * (h00 + h11) + 1e-9;
        h00 += lambda; h11 += lambda;
        const double det = h00 * h11 - h01 * h01;
        valid = sd > 1.0 && det > 1e-12;
        if (valid) { iH00 = h11 / det; iH01 = -h01 / det; iH11 = h00 / det; }
    }
};

// Zero-mean normalised cross correlation of a sampled P x P buffer with a patch. -1..1.
double Zncc(const Patch &T, const float *b)
{
    const int N = T.P * T.P;
    double m = 0;
    for (int k = 0; k < N; k++) m += b[k];
    m /= N;
    double dot = 0, v = 0;
    for (int k = 0; k < N; k++) {
        const double d = b[k] - m;
        dot += d * T.zm[k];
        v += d * d;
    }
    const double den = std::sqrt(v) * std::sqrt((double)T.sd * T.sd * N);
    return den > 1e-9 ? dot / den : 0.0;
}

// ------------------------------------------------------------------------------------------------ similarity warp (position + rotation + zoom)

// The ORIGINAL patch is followed with a similarity warp: x = pos + m * u, u = the patch pixel's offset from its centre, m = (1+a) + ib a complex number
// (|m| = zoom, arg m = turn). Rotation and zoom are then estimated instead of being mistaken for a small shift of the point, and the original patch can
// keep anchoring the position through a long turn or a move toward the camera.
struct SimModel {
    std::vector<float> s0, s1, s2, s3;    // steepest descent images: tx, ty, zoom (a), turn (b)
    double inv[16] = {};                   // inverse of the weighted 4 x 4 Gauss-Newton matrix
    bool valid = false;

    void Build(const Patch &T, const std::vector<float> &weight)
    {
        const int P = T.P, N = P * P;
        s0.resize(N); s1.resize(N); s2.resize(N); s3.resize(N);
        const float c = (P - 1) * 0.5f;
        double H[4][4] = {};
        for (int j = 0; j < P; j++)
            for (int i = 0; i < P; i++) {
                const int k = j * P + i;
                const float ux = i - c, uy = j - c;
                s0[k] = T.gx[k];
                s1[k] = T.gy[k];
                s2[k] = T.gx[k] * ux + T.gy[k] * uy;
                s3[k] = -T.gx[k] * uy + T.gy[k] * ux;
                const double sd[4] = { s0[k], s1[k], s2[k], s3[k] };
                for (int a = 0; a < 4; a++)
                    for (int b = 0; b < 4; b++)
                        H[a][b] += (double)weight[k] * sd[a] * sd[b];
            }
        double tr = H[0][0] + H[1][1] + H[2][2] + H[3][3];
        for (int a = 0; a < 4; a++) H[a][a] += 1e-3 * tr / 4 + 1e-9;

        // Gauss-Jordan with partial pivoting
        double A[4][8];
        for (int a = 0; a < 4; a++)
            for (int b = 0; b < 8; b++)
                A[a][b] = b < 4 ? H[a][b] : (b - 4 == a ? 1.0 : 0.0);
        valid = T.valid;
        for (int col = 0; col < 4 && valid; col++) {
            int piv = col;
            for (int r = col + 1; r < 4; r++) if (std::fabs(A[r][col]) > std::fabs(A[piv][col])) piv = r;
            if (std::fabs(A[piv][col]) < 1e-12) { valid = false; break; }
            if (piv != col) for (int b = 0; b < 8; b++) std::swap(A[piv][b], A[col][b]);
            const double d = A[col][col];
            for (int b = 0; b < 8; b++) A[col][b] /= d;
            for (int r = 0; r < 4; r++) {
                if (r == col) continue;
                const double f = A[r][col];
                if (f != 0.0) for (int b = 0; b < 8; b++) A[r][b] -= f * A[col][b];
            }
        }
        if (valid)
            for (int a = 0; a < 4; a++)
                for (int b = 0; b < 4; b++)
                    inv[a * 4 + b] = A[a][4 + b];
    }
};

// The patch as the warp (centre px, py; m = mre + i mim) sees it. Per pixel bilinear.
void SampleWarped(const Window &I, int P, float px, float py, float mre, float mim, float *out)
{
    const float c = (P - 1) * 0.5f;
    for (int j = 0; j < P; j++)
        for (int i = 0; i < P; i++) {
            const float ux = i - c, uy = j - c;
            const float x = px + mre * ux - mim * uy;
            const float y = py + mim * ux + mre * uy;
            const int ix = (int)std::floor(x), iy = (int)std::floor(y);
            const float fx = x - ix, fy = y - iy;
            out[j * P + i] = (1 - fy) * ((1 - fx) * I.At(ix, iy) + fx * I.At(ix + 1, iy))
                           + fy * ((1 - fx) * I.At(ix, iy + 1) + fx * I.At(ix + 1, iy + 1));
        }
}

// ------------------------------------------------------------------------------------------------ pyramid levels (coarse search)

struct Level {
    int w = 0, h = 0;
    std::vector<float> d;
};

void FromWindow(const Window &I, Level &out)       // level 0 as floats is not needed: this makes level 1 (half size) straight from the bytes
{
    out.w = I.w / 2; out.h = I.h / 2;
    out.d.resize((size_t)out.w * out.h);
    for (int y = 0; y < out.h; y++) {
        const uint8_t *r0 = I.p + (size_t)(2 * y) * I.pitch;
        const uint8_t *r1 = r0 + I.pitch;
        float *o = &out.d[(size_t)y * out.w];
        for (int x = 0; x < out.w; x++)
            o[x] = 0.25f * ((float)r0[2 * x] + r0[2 * x + 1] + r1[2 * x] + r1[2 * x + 1]);
    }
}

void Halve(const Level &in, Level &out)
{
    out.w = in.w / 2; out.h = in.h / 2;
    out.d.resize((size_t)out.w * out.h);
    for (int y = 0; y < out.h; y++) {
        const float *r0 = &in.d[(size_t)(2 * y) * in.w];
        const float *r1 = r0 + in.w;
        float *o = &out.d[(size_t)y * out.w];
        for (int x = 0; x < out.w; x++)
            o[x] = 0.25f * (r0[2 * x] + r0[2 * x + 1] + r1[2 * x] + r1[2 * x + 1]);
    }
}

// The patch at 1/k size (k = 2 or 4), zero-mean, with its norm.
struct SmallTemplate {
    int P = 0;
    std::vector<float> zm;
    double norm = 0;

    void Make(const Patch &T, int k)
    {
        P = T.P / k;
        zm.assign((size_t)P * P, 0.f);
        double m = 0;
        const float inv = 1.0f / (k * k);
        for (int j = 0; j < P; j++)
            for (int i = 0; i < P; i++) {
                float s = 0;
                for (int dj = 0; dj < k; dj++)
                    for (int di = 0; di < k; di++)
                        s += T.raw[(size_t)(j * k + dj) * T.P + i * k + di];
                zm[(size_t)j * P + i] = s * inv;
                m += s * inv;
            }
        m /= (double)P * P;
        double v = 0;
        for (float &z : zm) { z = (float)(z - m); v += (double)z * z; }
        norm = std::sqrt(v);
    }

    // Resample T.raw into a half-res template at scale factor 'scale' (scale > 1 = object zoomed in on screen).
    void MakeScaled(const Patch &T, float scale)
    {
        P = std::max(3, (int)std::lround(T.P * scale * 0.5f));
        zm.assign((size_t)P * P, 0.f);
        double m = 0;
        const float srcC = (T.P - 1) * 0.5f;
        const float dstC = (P - 1) * 0.5f;
        const float invS = 2.0f / std::max(0.1f, scale);
        for (int j = 0; j < P; j++) {
            const float sy = std::max(0.f, std::min((float)(T.P - 1), srcC + (j - dstC) * invS));
            const int iy = std::min(T.P - 2, (int)sy);
            const float fy = sy - iy;
            for (int i = 0; i < P; i++) {
                const float sx = std::max(0.f, std::min((float)(T.P - 1), srcC + (i - dstC) * invS));
                const int ix = std::min(T.P - 2, (int)sx);
                const float fx = sx - ix;
                const float v00 = T.raw[(size_t)iy * T.P + ix];
                const float v10 = T.raw[(size_t)iy * T.P + ix + 1];
                const float v01 = T.raw[(size_t)(iy + 1) * T.P + ix];
                const float v11 = T.raw[(size_t)(iy + 1) * T.P + ix + 1];
                const float val = (v00 * (1.f - fx) + v10 * fx) * (1.f - fy) + (v01 * (1.f - fx) + v11 * fx) * fy;
                zm[(size_t)j * P + i] = val;
                m += val;
            }
        }
        m /= (double)P * P;
        double v = 0;
        for (float &z : zm) { z = (float)(z - m); v += (double)z * z; }
        norm = std::sqrt(v);
    }
};

// ZNCC of a small template at one integer position of a level.
inline double ZnccAt(const Level &L, const SmallTemplate &T, int i0, int j0)
{
    const int P = T.P;
    double sum = 0, sq = 0, dot = 0;
    for (int j = 0; j < P; j++) {
        const float *r = &L.d[(size_t)(j0 + j) * L.w + i0];
        const float *t = &T.zm[(size_t)j * P];
        float s = 0, q = 0, d = 0;
        for (int i = 0; i < P; i++) {
            s += r[i];
            q += r[i] * r[i];
            d += r[i] * t[i];
        }
        sum += s; sq += q; dot += d;
    }
    const double n = (double)P * P;
    const double var = sq - sum * sum / n;
    if (var < 1e-6 || T.norm < 1e-9) return 0.0;
    return dot / (std::sqrt(var) * T.norm);
}

struct Match { int i = 0, j = 0; double score = -2; };

// Best integer position (top left of the template) in [i0..i1] x [j0..j1], clamped so the template stays inside the level.
Match Search(const Level &L, const SmallTemplate &T, int i0, int i1, int j0, int j1)
{
    Match best;
    i0 = std::max(i0, 0); j0 = std::max(j0, 0);
    i1 = std::min(i1, L.w - T.P); j1 = std::min(j1, L.h - T.P);
    for (int j = j0; j <= j1; j++)
        for (int i = i0; i <= i1; i++) {
            const double s = ZnccAt(L, T, i, j);
            if (s > best.score) { best.score = s; best.i = i; best.j = j; }
        }
    return best;
}

// The best candidates of a search: the local maxima of the ZNCC surface (a lookalike object is a second peak, not part of the first one),
// strongest first, at most maxK. `grid` is scratch. Same clamping as Search. `penalty(i, j)` is subtracted from the score before ranking
// (the motion prior: a peak far from where the point is expected has to be clearly better to win).
template <class Penalty>
void SearchTopK(const Level &L, const SmallTemplate &T, int i0, int i1, int j0, int j1, int maxK, std::vector<float> &grid,
                std::vector<Match> &out, Penalty penalty)
{
    out.clear();
    i0 = std::max(i0, 0); j0 = std::max(j0, 0);
    i1 = std::min(i1, L.w - T.P); j1 = std::min(j1, L.h - T.P);
    if (i1 < i0 || j1 < j0) return;
    const int gw = i1 - i0 + 1, gh = j1 - j0 + 1;
    grid.resize((size_t)gw * gh);
    for (int j = 0; j < gh; j++)
        for (int i = 0; i < gw; i++)
            grid[(size_t)j * gw + i] = (float)ZnccAt(L, T, i0 + i, j0 + j);

    for (int j = 0; j < gh; j++)
        for (int i = 0; i < gw; i++) {
            const float s = grid[(size_t)j * gw + i];
            bool peak = true;
            for (int dj = -1; dj <= 1 && peak; dj++)
                for (int di = -1; di <= 1; di++) {
                    if (!di && !dj) continue;
                    const int ni = i + di, nj = j + dj;
                    if (ni < 0 || nj < 0 || ni >= gw || nj >= gh) continue;
                    const float n = grid[(size_t)nj * gw + ni];
                    // a plateau counts once: the first of equal neighbours wins
                    if (n > s || (n == s && (dj < 0 || (dj == 0 && di < 0)))) { peak = false; break; }
                }
            if (!peak) continue;
            Match m; m.i = i0 + i; m.j = j0 + j; m.score = s - penalty(m.i, m.j);
            // keep the best maxK (small K: insertion into a sorted array)
            if ((int)out.size() < maxK) out.push_back(m);
            else if (m.score > out.back().score) out.back() = m;
            else continue;
            for (int k = (int)out.size() - 1; k > 0 && out[k].score > out[k - 1].score; k--) std::swap(out[k], out[k - 1]);
        }
}

}  // namespace

// ================================================================================================ the tracker

struct TkTracker {
    TkOptions o;
    int P = 24;
    std::vector<float> weight;        // P x P, round window: the middle counts more than the corners
    Patch ref, cur;                   // the original patch and the recent one
    SimModel sim;                     // warp model of `ref`
    float refRe = 1, refIm = 0;       // where `ref` is now: zoom and turn of the picture relative to it (complex m)
    int refMiss = 0;                  // frames in a row the original no longer matched while the recent patch did
    bool hasRef = false;
    float x = 0, y = 0;               // where the point is (picture pixels)
    float vx = 0, vy = 0;             // smoothed speed, pixels per frame
    int lostRun = 0;
    int goodRun = 0;                  // frames in a row the point was found (templates are only updated from a steady run)

    // scratch (grow only)
    Level l2, l4;
    SmallTemplate t2, t4;
    std::vector<float> buf, grid;
    std::vector<Match> peaks;

    int SearchNow() const
    {
        // 1x, 1.5x, 2x of the search while lost. It used to grow to 4x: a big search area in a busy picture only finds lookalikes.
        const int grow = std::min(lostRun, 2);
        return std::min(256, o.search_radius + o.search_radius * grow / 2);
    }
    // The motion prior: how much a candidate `d` pixels from the predicted place is held against. A moving thing keeps its speed, a lookalike
    // 60 pixels away does not. NOT weaker while lost: a point that was hidden for a few frames is almost always still close to where it was,
    // and "anything that looks alike, anywhere" is exactly how a lost track jumps to another object.
    float Prior(float d) const
    {
        return 0.30f * std::min(1.0f, d / (float)o.search_radius);
    }
    // How far from the prediction a match may be before it has to be near perfect to be believed. Grows a little while the point is lost
    // (it kept moving while hidden).
    float FarLimit() const
    {
        return (0.25f + 0.04f * std::min(lostRun, 20)) * o.search_radius;
    }
    void PredictPoint(float &px, float &py) const
    {
        const float lim = o.search_radius * 0.5f;
        px = x + std::max(-lim, std::min(lim, vx));
        py = y + std::max(-lim, std::min(lim, vy));
    }
    void MakeWeights()
    {
        weight.resize((size_t)P * P);
        const float c = (P - 1) * 0.5f, s = P * 0.30f;
        for (int j = 0; j < P; j++)
            for (int i = 0; i < P; i++) {
                const float dx = i - c, dy = j - c;
                weight[(size_t)j * P + i] = std::exp(-(dx * dx + dy * dy) / (2 * s * s));
            }
    }

    // Sub-pixel Lucas-Kanade (inverse compositional, translation) of patch T at (px, py), window coordinates. Brightness and contrast of the sampled patch are
    // normalised to the patch's, so exposure changes do not matter. false: could not refine (flat, or it wandered further than maxShift); px, py are left as given.
    bool Refine(const Window &I, const Patch &T, float &px, float &py, float maxShift)
    {
        if (!T.valid) return false;
        const int N = P * P;
        buf.resize((size_t)N);
        float cx = px, cy = py;
        for (int it = 0; it < 10; it++) {
            SamplePatch(I, cx, cy, P, buf.data());
            double m = 0;
            for (int k = 0; k < N; k++) m += buf[k];
            m /= N;
            double v = 0;
            for (int k = 0; k < N; k++) { const double d = buf[k] - m; v += d * d; }
            const double sd = std::sqrt(v / N);
            if (sd < 0.5) return false;
            const float s = (float)(T.sd / sd);
            double b0 = 0, b1 = 0;
            for (int k = 0; k < N; k++) {
                const float e = s * (float)(buf[k] - m) - T.zm[k];
                b0 += weight[k] * T.gx[k] * e;
                b1 += weight[k] * T.gy[k] * e;
            }
            const double dx = T.iH00 * b0 + T.iH01 * b1;
            const double dy = T.iH01 * b0 + T.iH11 * b1;
            cx -= (float)dx; cy -= (float)dy;
            if (std::hypot(cx - px, cy - py) > maxShift) return false;
            if (dx * dx + dy * dy < 1e-5) break;
        }
        px = cx; py = cy;
        return true;
    }

    // Sub-pixel fit of the ORIGINAL patch with the similarity warp (inverse compositional Lucas-Kanade, 4 parameters), starting at (px, py) with zoom / turn
    // (mre, mim). false: no sane fit (flat, wandered more than maxShift, or zoomed outside 0.5..2). Brightness and contrast are normalised like in Refine.
    bool RefineSim(const Window &I, float &px, float &py, float &mre, float &mim, float maxShift)
    {
        if (!sim.valid) return false;
        const int N = P * P;
        const float c = (P - 1) * 0.5f;
        buf.resize((size_t)N);
        const float sx0 = px, sy0 = py;
        float x = px, y = py, re = mre, im = mim;
        for (int it = 0; it < 12; it++) {
            SampleWarped(I, P, x, y, re, im, buf.data());
            double m = 0;
            for (int k = 0; k < N; k++) m += buf[k];
            m /= N;
            double v = 0;
            for (int k = 0; k < N; k++) { const double d = buf[k] - m; v += d * d; }
            const double sd = std::sqrt(v / N);
            if (sd < 0.5) return false;
            const float sc = (float)(ref.sd / sd);
            double b[4] = {};
            for (int k = 0; k < N; k++) {
                const double e = weight[k] * (sc * (buf[k] - m) - ref.zm[k]);
                b[0] += sim.s0[k] * e; b[1] += sim.s1[k] * e; b[2] += sim.s2[k] * e; b[3] += sim.s3[k] * e;
            }
            double d[4];
            for (int a = 0; a < 4; a++)
                d[a] = sim.inv[a * 4] * b[0] + sim.inv[a * 4 + 1] * b[1] + sim.inv[a * 4 + 2] * b[2] + sim.inv[a * 4 + 3] * b[3];

            // W(p) <- W(p) o W(dp)^-1  (complex numbers: m' = m / m_d, t' = t - m' * t_d)
            const double mdr = 1.0 + d[2], mdi = d[3];
            const double den = mdr * mdr + mdi * mdi;
            if (den < 1e-6) return false;
            const double nre = (re * mdr + im * mdi) / den, nim = (im * mdr - re * mdi) / den;
            x -= (float)(nre * d[0] - nim * d[1]);
            y -= (float)(nre * d[1] + nim * d[0]);
            re = (float)nre; im = (float)nim;

            const double zoom = std::hypot(re, im);
            if (zoom < 0.35 || zoom > 2.8) return false;
            if (std::hypot(x - sx0, y - sy0) > maxShift) return false;
            if (d[0] * d[0] + d[1] * d[1] < 1e-5 && std::fabs(d[2]) < 2e-4 && std::fabs(d[3]) < 2e-4) break;
        }
        (void)c;
        px = x; py = y; mre = re; mim = im;
        return true;
    }

    // Normalised correlation of the original patch with the picture as the warp sees it.
    double ScoreSim(const Window &I, float px, float py, float mre, float mim)
    {
        buf.resize((size_t)P * P);
        SampleWarped(I, P, px, py, mre, mim, buf.data());
        return Zncc(ref, buf.data());
    }

    // Normalised correlation of patch T with the picture at (px, py).
    double Score(const Window &I, const Patch &T, float px, float py)
    {
        buf.resize((size_t)P * P);
        SamplePatch(I, px, py, P, buf.data());
        return Zncc(T, buf.data());
    }

    void Learn(Patch &T, const Window &I, float px, float py)
    {
        buf.resize((size_t)P * P);
        SamplePatch(I, px, py, P, buf.data());
        T.Set(buf.data(), P, weight);
    }
};

static void ClampOptions(TkOptions &o)
{
    o.patch_size = std::max(8, std::min(64, (o.patch_size / 4) * 4));
    o.search_radius = std::max(8, std::min(256, o.search_radius));
    o.min_confidence = std::max(0.f, std::min(0.99f, o.min_confidence));
    o.anchor_confidence = std::max(0.f, std::min(0.99f, o.anchor_confidence));
    o.max_lost_frames = std::max(1, std::min(1000, o.max_lost_frames));
    o.follow_confidence = std::max(0.5f, std::min(0.99f, o.follow_confidence));
}

static void MakeRoi(float cx, float cy, int half, TkRoi *roi)
{
    half = std::min(half, TK_MAX_ROI / 2 - 1);
    roi->x = (int)std::lround(cx) - half;
    roi->y = (int)std::lround(cy) - half;
    roi->w = roi->h = 2 * half + 1;
}

static bool RoiOk(const TkRoi *r, const unsigned char *gray, int pitch)
{
    return gray && r && r->w > 8 && r->h > 8 && r->w <= TK_MAX_ROI && r->h <= TK_MAX_ROI && pitch >= r->w;
}

extern "C" {

TK_API void tk_default_options(TkOptions *o)
{
    if (!o) return;
    o->patch_size = 24;
    o->search_radius = 64;
    o->min_confidence = 0.75f;
    o->anchor_confidence = 0.78f;
    o->max_lost_frames = 60;
    o->follow_confidence = 0.82f;
}

TK_API TkTracker *tk_create(const TkOptions *opt)
{
    TkTracker *t = new (std::nothrow) TkTracker();
    if (!t) return NULL;
    if (opt) t->o = *opt; else tk_default_options(&t->o);
    ClampOptions(t->o);
    t->P = t->o.patch_size;
    try { t->MakeWeights(); } catch (...) { delete t; return NULL; }
    return t;
}

TK_API void tk_destroy(TkTracker *t) { delete t; }

TK_API void tk_init_roi(const TkTracker *t, float x, float y, TkRoi *roi)
{
    if (!t || !roi) return;
    MakeRoi(x, y, t->P / 2 + 10, roi);
}

TK_API int tk_init(TkTracker *t, const unsigned char *gray, int pitch, const TkRoi *roi, float x, float y, TkInitInfo *info)
{
    if (!t || !RoiOk(roi, gray, pitch)) return -1;
    try {
        const Window I = { gray, pitch, roi->w, roi->h, roi->x, roi->y };
        const float wx = x - roi->x, wy = y - roi->y;

        t->Learn(t->ref, I, wx, wy);
        t->sim.Build(t->ref, t->weight);
        t->refRe = 1; t->refIm = 0; t->refMiss = 0;
        t->cur = t->ref;
        t->hasRef = true;
        t->x = x; t->y = y;
        t->vx = t->vy = 0;
        t->lostRun = 0;
        t->goodRun = 3;

        if (info) {
            info->texture = (float)t->ref.sd;
            // How much the patch looks like itself moved by 3 pixels: a corner hardly does, a straight edge does along the edge, flat paint everywhere
            double worst = -1;
            static const int D[8][2] = { {3,0},{-3,0},{0,3},{0,-3},{3,3},{-3,-3},{3,-3},{-3,3} };
            std::vector<float> tmp((size_t)t->P * t->P);
            for (const auto &d : D) {
                SamplePatch(I, wx + d[0], wy + d[1], t->P, tmp.data());
                worst = std::max(worst, Zncc(t->ref, tmp.data()));
            }
            info->distinctness = t->ref.sd < 1.0 ? 0.f : (float)std::max(0.0, std::min(1.0, 1.0 - std::max(0.0, worst)));
        }
        return 0;
    } catch (...) {
        return -1;
    }
}

TK_API void tk_next_roi(const TkTracker *t, TkRoi *roi)
{
    if (!t || !roi) return;
    float px, py;
    t->PredictPoint(px, py);
    MakeRoi(px, py, t->SearchNow() + t->P / 2 + 6, roi);
}

TK_API int tk_track(TkTracker *t, const unsigned char *gray, int pitch, const TkRoi *roi, TkResult *res)
{
    if (!t || !res || !RoiOk(roi, gray, pitch) || !t->hasRef) return -1;
    try {
        const Window I = { gray, pitch, roi->w, roi->h, roi->x, roi->y };
        const int P = t->P;
        const float h = (P - 1) * 0.5f;

        float predX, predY;
        t->PredictPoint(predX, predY);
        const float cx = predX - roi->x, cy = predY - roi->y;     // prediction in window coordinates
        const int S = t->SearchNow();

        // Wide re-acquisition mode: when the caller passes a larger ROI after a lost frame, search the entire ROI
        // across a wide range of zoom scales with no distance penalty so sudden zoom-ins/outs and jumps lock right back on.
        const bool wideMode = (roi->w > 2 * S + P + 24) || (roi->h > 2 * S + P + 24);
        if (wideMode) {
            if (!t->sim.valid) {
                res->confidence = 0.f;
                res->lost = 1;
                res->x = t->x;
                res->y = t->y;
                res->stop = t->lostRun >= t->o.max_lost_frames ? 1 : 0;
                return 0;
            }
            FromWindow(I, t->l2);
            static const float wideScales[] = { 0.70f, 0.85f, 1.0f, 1.25f, 1.50f, 1.85f };
            double bestZ = 0.0, bestAdj = -1.0;
            float bestX = cx, bestY = cy, bestRe = t->refRe, bestIm = t->refIm;
            const float maxDim = std::max(1.0f, (float)std::max(roi->w, roi->h));
            std::vector<Match> sp;
            for (float sc : wideScales) {
                SmallTemplate st;
                st.MakeScaled(t->ref, sc);
                if (st.norm < 1e-3 || st.P >= t->l2.w || st.P >= t->l2.h)
                    continue;
                const float sh = (st.P - 1) * 0.5f;
                auto softPen = [&](int i, int j) {
                    const float wx = (i + sh) * 2.0f + 0.5f;
                    const float wy = (j + sh) * 2.0f + 0.5f;
                    return 0.08f * std::min(1.0f, std::hypot(wx - cx, wy - cy) / maxDim);
                };
                SearchTopK(t->l2, st, 0, t->l2.w - st.P, 0, t->l2.h - st.P, 4, t->grid, sp, softPen);
                for (const Match &m : sp) {
                    float ax = (m.i + sh) * 2.0f + 0.5f;
                    float ay = (m.j + sh) * 2.0f + 0.5f;
                    float are = sc, aim = 0.0f;
                    if (!t->RefineSim(I, ax, ay, are, aim, 6.0f))
                        continue;
                    const double zr = t->ScoreSim(I, ax, ay, are, aim);
                    const double adj = zr - 0.08 * std::min(1.0, (double)std::hypot(ax - cx, ay - cy) / maxDim);
                    if (adj > bestAdj) {
                        bestAdj = adj;
                        bestZ = zr;
                        bestX = ax;
                        bestY = ay;
                        bestRe = are;
                        bestIm = aim;
                    }
                }
            }
            const float wideBar = std::max(t->o.min_confidence, 0.86f);
            if (bestZ >= wideBar) {
                const float outX = bestX + roi->x, outY = bestY + roi->y;
                t->lostRun = 0;
                t->goodRun++;
                t->refRe = bestRe;
                t->refIm = bestIm;
                t->vx = 0.f;
                t->vy = 0.f;
                t->x = outX;
                t->y = outY;
                t->Learn(t->cur, I, bestX, bestY);
                res->confidence = (float)std::max(0.0, std::min(1.0, bestZ));
                res->lost = 0;
                res->x = outX;
                res->y = outY;
                res->stop = 0;
            } else {
                res->confidence = (float)std::max(0.0, std::min(1.0, bestZ));
                res->lost = 1;
                res->x = t->x;
                res->y = t->y;
                res->stop = t->lostRun >= t->o.max_lost_frames ? 1 : 0;
            }
            return 0;
        }

        // ---- 1. coarse search on a 1/4 (or 1/2) size copy: x = k * I0 + h  (I0: template top left in the level)
        FromWindow(I, t->l2);
        t->t2.Make(t->cur, 2);
        const int K = P >= 24 ? 4 : 2;
        const Level *coarse = &t->l2;
        const SmallTemplate *ct = &t->t2;
        if (K == 4) {
            Halve(t->l2, t->l4);
            t->t4.Make(t->cur, 4);
            coarse = &t->l4;
            ct = &t->t4;
        }
        auto lo = [&](float c) { return (int)std::floor((c - S - h) / K); };
        auto hi = [&](float c) { return (int)std::ceil((c + S - h) / K); };
        // Several candidates, not only the best peak: in a picture full of lookalikes (cars in a jam, windows, tiles) the best peak of the
        // coarse search is often the wrong object. Each candidate is refined, then they compete with the motion prior held against them.
        auto coarsePenalty = [&](int i, int j) { return 0.5f * t->Prior(std::hypot(K * i + h - cx, K * j + h - cy)); };
        SearchTopK(*coarse, *ct, lo(cx), hi(cx), lo(cy), hi(cy), 8, t->grid, t->peaks, coarsePenalty);

        struct Cand { float x, y; double zncc, adj; float d; };
        Cand cand[8];
        int nc = 0;
        t->buf.resize((size_t)P * P);
        for (const Match &m : t->peaks) {
            // whole pixel refinement: 1/2 size, then full size
            int i2 = K == 4 ? m.i * 2 : m.i, j2 = K == 4 ? m.j * 2 : m.j;     // template top left at 1/2 size
            if (K == 4) {
                Match m2 = Search(t->l2, t->t2, i2 - 2, i2 + 2, j2 - 2, j2 + 2);
                if (m2.score > -1.5) { i2 = m2.i; j2 = m2.j; }
            }
            const int i0 = i2 * 2, j0 = j2 * 2;
            double bestS = -2;
            int bi = i0, bj = j0;
            for (int dj = -2; dj <= 2; dj++)
                for (int di = -2; di <= 2; di++) {
                    const int ti = i0 + di, tj = j0 + dj;
                    SamplePatch(I, ti + h, tj + h, P, t->buf.data());
                    const double sc = Zncc(t->cur, t->buf.data());
                    if (sc > bestS) { bestS = sc; bi = ti; bj = tj; }
                }
            Cand c;
            c.x = bi + h; c.y = bj + h; c.zncc = bestS;
            c.d = std::hypot(c.x - cx, c.y - cy);
            c.adj = bestS - t->Prior(c.d);
            bool dup = false;                                      // two coarse peaks can settle on the same spot
            for (int k = 0; k < nc; k++)
                if (std::hypot(cand[k].x - c.x, cand[k].y - c.y) < 3.0f) { if (c.adj > cand[k].adj) cand[k] = c; dup = true; break; }
            if (!dup && nc < 8) cand[nc++] = c;
        }

        bool found = nc > 0;
        bool ambiguous = false;
        float fx = cx, fy = cy;
        if (found) {
            int win = 0;
            for (int k = 1; k < nc; k++) if (cand[k].adj > cand[win].adj) win = k;
            // Ambiguous: another place, clearly apart, is nearly as good, and the winner is not where the point was expected. Then a guess
            // is worse than a gap (the keys bridge a gap; a wrong object drags the sticker away).
            if (cand[win].d > 0.2f * t->o.search_radius)
                for (int k = 0; k < nc; k++)
                    if (k != win && std::hypot(cand[k].x - cand[win].x, cand[k].y - cand[win].y) > 0.5f * P && cand[win].adj - cand[k].adj < 0.04)
                        ambiguous = true;
            fx = cand[win].x; fy = cand[win].y;

            // ---- sub-pixel, against the recent patch
            float rx = fx, ry = fy;
            if (t->Refine(I, t->cur, rx, ry, 3.0f)) { fx = rx; fy = ry; }
        }

        double conf = found ? t->Score(I, t->cur, fx, fy) : 0.0;

        // ---- 4. drift guard: let the ORIGINAL patch pull the result back, following its turn and zoom
        bool anchored = false;
        if (found && t->hasRef) {
            float ax = fx, ay = fy, are = t->refRe, aim = t->refIm;
            if (t->RefineSim(I, ax, ay, are, aim, 3.0f)) {
                const double zr = t->ScoreSim(I, ax, ay, are, aim);
                if (zr >= t->o.anchor_confidence) {
                    fx = ax; fy = ay;
                    t->refRe = are; t->refIm = aim;
                    conf = std::max(conf, zr);
                    anchored = true;
                }
            }
        }

        // ---- result
        const float bar = t->lostRun > 0 ? std::min(0.95f, t->o.min_confidence + 0.10f) : t->o.min_confidence;
        float outX = fx + roi->x, outY = fy + roi->y;
        float dPred = std::hypot(outX - predX, outY - predY);
        bool scaleRecovered = false;

        // Multi-scale similarity fallback: when a sudden zoom-in / zoom-out breaks the 1.0x pass, search the original reference patch at multiple scales
        const bool primaryFailed = !found || ambiguous || conf < bar || (conf < 0.97 && dPred > t->FarLimit());
        if (primaryFailed && t->hasRef && t->sim.valid) {
            static const float scales[] = { 0.65f, 0.80f, 1.25f, 1.50f, 1.85f };
            double bestZ = conf;
            float bestX = fx, bestY = fy, bestRe = t->refRe, bestIm = t->refIm;
            std::vector<Match> sp;
            for (float sc : scales) {
                SmallTemplate st;
                st.MakeScaled(t->ref, sc);
                if (st.norm < 1e-3 || st.P >= t->l2.w || st.P >= t->l2.h)
                    continue;
                const float sh = (st.P - 1) * 0.5f;
                const int sloX = (int)std::floor((cx - S) * 0.5f - sh);
                const int shiX = (int)std::ceil((cx + S) * 0.5f - sh);
                const int sloY = (int)std::floor((cy - S) * 0.5f - sh);
                const int shiY = (int)std::ceil((cy + S) * 0.5f - sh);
                auto pen = [&](int i, int j) {
                    const float wx = (i + sh) * 2.0f + 0.5f;
                    const float wy = (j + sh) * 2.0f + 0.5f;
                    return 0.15f * t->Prior(std::hypot(wx - cx, wy - cy));
                };
                SearchTopK(t->l2, st, sloX, shiX, sloY, shiY, 4, t->grid, sp, pen);
                for (const Match &m : sp) {
                    float ax = (m.i + sh) * 2.0f + 0.5f;
                    float ay = (m.j + sh) * 2.0f + 0.5f;
                    float are = sc, aim = 0.0f;
                    if (!t->RefineSim(I, ax, ay, are, aim, 4.0f))
                        continue;
                    const double zr = t->ScoreSim(I, ax, ay, are, aim);
                    if (zr > bestZ) {
                        bestZ = zr;
                        bestX = ax;
                        bestY = ay;
                        bestRe = are;
                        bestIm = aim;
                    }
                }
            }
            if (bestZ >= bar && bestZ > conf) {
                fx = bestX;
                fy = bestY;
                conf = bestZ;
                t->refRe = bestRe;
                t->refIm = bestIm;
                outX = fx + roi->x;
                outY = fy + roi->y;
                dPred = std::hypot(outX - predX, outY - predY);
                found = true;
                ambiguous = false;
                anchored = true;
                scaleRecovered = true;
            }
        }

        // Coming back after a gap needs a better match than carrying on: a lookalike passes the normal bar, the real thing seldom fails this one.
        bool lost = !found || ambiguous || conf < bar;
        // A hijack looks like this: something that is only half like the patch (the edge of whatever covers the point, or a lookalike) sitting far
        // from where the point should be. A real fast move matches almost perfectly, so a sudden far jump without a near perfect match is not believed.
        if (!lost && conf < 0.97 && !(anchored && conf >= 0.88) && dPred > t->FarLimit())
            lost = true;
        res->confidence = (float)std::max(0.0, std::min(1.0, conf));
        res->lost = lost ? 1 : 0;

        if (lost) {
            t->lostRun++;
            t->goodRun = 0;
            // Keep going along the way it was heading, slower and slower; the search grows (SearchNow)
            t->x = predX; t->y = predY;
            t->vx *= 0.8f; t->vy *= 0.8f;
            res->x = t->x; res->y = t->y;
            res->stop = t->lostRun >= t->o.max_lost_frames ? 1 : 0;
            return 0;
        }

        t->lostRun = 0;
        t->goodRun++;
        t->vx = 0.5f * t->vx + 0.5f * (outX - t->x);
        t->vy = 0.5f * t->vy + 0.5f * (outY - t->y);
        t->x = outX; t->y = outY;
        res->x = outX; res->y = outY;
        res->stop = 0;
        if (scaleRecovered)
            t->Learn(t->cur, I, fx, fy); // adapt cur template immediately to the new zoomed scale

        // Templates are only learned from a TRUSTED frame: a long steady run, a near perfect match, close to where the point was expected.
        // (Learning from a so-so match after a hop to a lookalike is how a tracker locks onto the wrong object for good.)
        const bool near = conf >= 0.9 && dPred <= 0.15f * t->o.search_radius + 2.0f;
        const bool trusted = t->goodRun >= 3 && near;

        // The original may stop matching (it turned or changed more than a similarity can follow, the object changed). When the recent patch is sure
        // and the original has been off for a long steady stretch, the original is learned again from here.
        if (anchored) t->refMiss = 0;
        else if (trusted && conf >= 0.93 && ++t->refMiss >= 6 && t->goodRun >= 6) {
            t->Learn(t->ref, I, fx, fy);
            t->sim.Build(t->ref, t->weight);
            t->refRe = 1; t->refIm = 0; t->refMiss = 0;
        }

        // The recent patch follows slow changes. Replacing it often would blur it (every re-sampling is a bilinear blur), so only when it stopped matching well.
        // A face that turns, or a body that rotates, lowers the match gradually: below 0.9 the patch used to freeze and the match then fell under the lost bar a few
        // frames later. After a steady run (3 good frames) the recent patch keeps following down to follow_confidence (0.82), still only close to where the point was expected;
        // the original patch (the drift guard above) keeps pulling the result back, so a slow follow does not wander off.
        const bool follow = t->goodRun >= 3 && conf >= t->o.follow_confidence && dPred <= 0.15f * t->o.search_radius + 2.0f;
        if ((near || follow) && t->Score(I, t->cur, fx, fy) < 0.97)
            t->Learn(t->cur, I, fx, fy);
        return 0;
    } catch (...) {
        return -1;
    }
}

TK_API int tk_correct(TkTracker *t, const unsigned char *gray, int pitch, const TkRoi *roi, float x, float y)
{
    if (!t || !RoiOk(roi, gray, pitch) || !t->hasRef) return -1;
    try {
        const Window I = { gray, pitch, roi->w, roi->h, roi->x, roi->y };
        t->Learn(t->cur, I, x - roi->x, y - roi->y);
        t->x = x; t->y = y;
        t->vx = t->vy = 0;
        t->lostRun = 0;
        t->goodRun = 3;
        return 0;
    } catch (...) {
        return -1;
    }
}

}  // extern "C"
