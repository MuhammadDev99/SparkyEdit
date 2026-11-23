// RtCutoutPack: the plain C++ half of alpha tested ray traced shadows (no Diligent, no Windows: unit tested on its own, see Tests/CutoutPackTest.cpp).
//
// A cut out part (glTF MASK: leaves, grass sprites, fences) is traced like any other part, but its BLAS is NOT opaque: when a shadow ray reaches one of its triangles the
// receiver's pixel shader gets a CANDIDATE hit and decides itself whether it counts, by looking at the part's alpha texture where the ray crossed the triangle. For that the shader
// needs, per cut out part, its triangles' indices and UVs and its alpha. Those live in two objects created once, with a fixed size (a mutable shader variable is bound once):
//
//   * TABLE, a raw buffer of 32 bit words: one entry of 8 words per part (indexed by the part index = the TLAS instance's custom id, low kCutPartBits bits):
//         word 0  heap word offset of the indices (3 per triangle, the order the BLAS was built with, so PrimitiveIndex() * 3 finds a triangle)
//         word 1  heap word offset of the UVs
//         word 2  alpha slice (kCutNoTexture: the material has no texture, every hit counts)
//         word 3  width | height << 16 of the alpha picture in that slice
//         word 4  alpha cut off (float bits)       word 5  base alpha (float bits)        words 6, 7 unused
//   * HEAP, a raw buffer of 32 bit words: per part its indices, then its UVs (2 floats per vertex).
//   * ALPHA, a Texture2DArray<R8> of slices of kCutSliceSize x kCutSliceSize. A picture bigger than a slice is box filtered down. Parts with the same picture share a slice.
// None of them has a fixed size: each starts small (kCutInitial*) and DOUBLES when it is full (the contents are copied over and the host binds the new object everywhere).
// The only ends are the hardware's: kCutPartBits (4 million parts), kCutMaxHeapWords (2 GB of geometry), kCutMaxSlices (a texture array is at most 2048 slices: that many DIFFERENT pictures).
//
// The shader (kMeshPSRt in Shaders/RtTraceShaders.h) does exactly what CutoutPasses() below does; the test runs this reference against real geometry.
#pragma once

#include <algorithm>
#include <cmath>
#include <cstdint>
#include <cstring>
#include <iterator>
#include <map>
#include <vector>

namespace SparkyRt
{

constexpr int      kCutEntryWords     = 8;
constexpr int      kCutInitialSlots   = 4096;                      // table entries at the start (doubles)
constexpr uint32_t kCutInitialHeapWords = 1u << 20;                // 4 MB of indices + UVs at the start (doubles)
constexpr uint32_t kCutMaxHeapWords   = 1u << 29;                  // 2 GB: a byte offset still fits 32 bits in the shader
constexpr int      kCutSliceSize      = 1024;                      // side of one alpha slice
constexpr int      kCutInitialSlices  = 8;                         // alpha slices at the start (doubles)
constexpr int      kCutMaxSlices      = 2048;                      // the size limit of a texture array
constexpr uint32_t kCutNoTexture  = 0xFFFFFFFFu;

// The TLAS instance's custom id of a cut out part: its index (low kCutPartBits bits) and the texture filtering of the draw (the 3D Options choice: 0 smooth, 1 pixelated,
// 2 nearest) above it. The id is 24 bits wide in the shader (InstanceID()). A pixelated / nearest model shows hard square texels, so its shadow must test ONE texel
// too, instead of a bilinear blend that would round every texel into a blob.
constexpr int      kCutPartBits   = 22;
constexpr uint32_t kCutPartMask   = (1u << kCutPartBits) - 1u;
inline uint32_t    CustomId(uint32_t part, int filter) { return (part & kCutPartMask) | ((uint32_t)std::min(std::max(filter, 0), 2) << kCutPartBits); }

// First fit allocator over a range of words, with coalescing of neighbouring free blocks
class WordAllocator
{
public:
    void Init(uint32_t base, uint32_t size)
    {
        free_.clear();
        if (size)
            free_[base] = size;
    }
    bool Alloc(uint32_t n, uint32_t& off)
    {
        if (n == 0)
            n = 1;
        for (auto it = free_.begin(); it != free_.end(); ++it)
            if (it->second >= n)
            {
                off                 = it->first;
                const uint32_t rest = it->second - n;
                const uint32_t next = it->first + n;
                free_.erase(it);
                if (rest)
                    free_[next] = rest;
                return true;
            }
        return false;
    }
    void Free(uint32_t off, uint32_t n)
    {
        if (n == 0)
            n = 1;
        auto it = free_.emplace(off, n).first;
        auto nx = std::next(it);
        if (nx != free_.end() && it->first + it->second == nx->first)
        {
            it->second += nx->second;
            free_.erase(nx);
        }
        if (it != free_.begin())
        {
            auto pv = std::prev(it);
            if (pv->first + pv->second == it->first)
            {
                pv->second += it->second;
                free_.erase(it);
            }
        }
    }
    // The range [oldEnd, newEnd) became available (the buffer behind the allocator grew)
    void Grow(uint32_t oldEnd, uint32_t newEnd)
    {
        if (newEnd > oldEnd)
            Free(oldEnd, newEnd - oldEnd);
    }
    uint32_t FreeWords() const
    {
        uint32_t s = 0;
        for (const auto& b : free_)
            s += b.second;
        return s;
    }
    size_t Blocks() const { return free_.size(); }

private:
    std::map<uint32_t, uint32_t> free_;
};

// The alpha channel of an RGBA picture (straight alpha, row 0 = top), box filtered down so that neither side is above maxSide.
inline void AlphaFromRgba(const uint8_t* rgba, int w, int h, int maxSide, std::vector<uint8_t>& out, int& ow, int& oh)
{
    const int f = std::max(1, (std::max(w, h) + maxSide - 1) / maxSide);
    ow          = (w + f - 1) / f;
    oh          = (h + f - 1) / f;
    out.assign((size_t)ow * (size_t)oh, 0);
    for (int y = 0; y < oh; ++y)
        for (int x = 0; x < ow; ++x)
        {
            uint32_t sum = 0, cnt = 0;
            for (int sy = y * f; sy < std::min(h, y * f + f); ++sy)
                for (int sx = x * f; sx < std::min(w, x * f + f); ++sx)
                {
                    sum += rgba[((size_t)sy * (size_t)w + (size_t)sx) * 4 + 3];
                    ++cnt;
                }
            out[(size_t)y * (size_t)ow + (size_t)x] = (uint8_t)((sum + cnt / 2) / std::max(cnt, 1u));
        }
}

inline uint64_t HashAlpha(const std::vector<uint8_t>& a, int w, int h)
{
    uint64_t hsh = 1469598103934665603ull;
    auto     mix = [&](const void* p, size_t n) {
        const unsigned char* b = static_cast<const unsigned char*>(p);
        for (size_t i = 0; i < n; ++i)
        {
            hsh ^= b[i];
            hsh *= 1099511628211ull;
        }
    };
    mix(&w, sizeof(w));
    mix(&h, sizeof(h));
    mix(a.data(), a.size());
    return hsh;
}

inline uint32_t FloatBits(float f)
{
    uint32_t u;
    std::memcpy(&u, &f, 4);
    return u;
}
inline float BitsFloat(uint32_t u)
{
    float f;
    std::memcpy(&f, &u, 4);
    return f;
}

// A part's heap block: its indices, then its UVs. verts: vertexCount vertices of strideFloats floats, the uv at floats 6 and 7 (position 0..2, normal 3..5).
inline void PackGeometry(const float* verts, int strideFloats, int vertexCount, const uint32_t* idx, int indexCount, std::vector<uint32_t>& out)
{
    out.resize((size_t)indexCount + (size_t)vertexCount * 2);
    for (int i = 0; i < indexCount; ++i)
        out[(size_t)i] = idx[i];
    for (int v = 0; v < vertexCount; ++v)
    {
        out[(size_t)indexCount + (size_t)v * 2]     = FloatBits(verts[(size_t)v * (size_t)strideFloats + 6]);
        out[(size_t)indexCount + (size_t)v * 2 + 1] = FloatBits(verts[(size_t)v * (size_t)strideFloats + 7]);
    }
}

inline void WriteEntry(uint32_t* e, uint32_t indexOff, uint32_t uvOff, uint32_t slice, int w, int h, float cutoff, float baseAlpha)
{
    e[0] = indexOff;
    e[1] = uvOff;
    e[2] = slice;
    e[3] = (uint32_t)w | ((uint32_t)h << 16);
    e[4] = FloatBits(cutoff);
    e[5] = FloatBits(baseAlpha);
    e[6] = e[7] = 0;
}

// ---- the reference of the shader ----
// Bilinear alpha at uv with repeat addressing. texel(slice, x, y) = the stored alpha 0..1.
template <class TexelFn>
inline float AlphaAt(TexelFn texel, uint32_t slice, int dw, int dh, float u, float v)
{
    const float fu = u - std::floor(u), fv = v - std::floor(v); // frac
    const float px = fu * (float)dw - 0.5f, py = fv * (float)dh - 0.5f;
    const float flx = std::floor(px), fly = std::floor(py);
    const float fx = px - flx, fy = py - fly;
    const int   x0 = (((int)flx % dw) + dw) % dw, y0 = (((int)fly % dh) + dh) % dh;
    const int   x1 = ((((int)flx + 1) % dw) + dw) % dw, y1 = ((((int)fly + 1) % dh) + dh) % dh;
    const float a00 = texel(slice, x0, y0), a10 = texel(slice, x1, y0), a01 = texel(slice, x0, y1), a11 = texel(slice, x1, y1);
    const float top = a00 + (a10 - a00) * fx, bot = a01 + (a11 - a01) * fx;
    return top + (bot - top) * fy;
}

// The alpha of the one texel uv falls in (repeat addressing): what a nearest filtered texture read gives.
template <class TexelFn>
inline float NearestAlphaAt(TexelFn texel, uint32_t slice, int dw, int dh, float u, float v)
{
    const float fu = u - std::floor(u), fv = v - std::floor(v); // frac
    const int   x  = std::min((int)(fu * (float)dw), dw - 1);
    const int   y  = std::min((int)(fv * (float)dh), dh - 1);
    return texel(slice, x, y);
}

// Does a shadow ray's candidate hit count? id = the instance's custom id (CustomId: the part index and the draw's texture filter), prim = the triangle (PrimitiveIndex),
// (b1, b2) = the hit's barycentrics (weights of vertices 1 and 2). table / heap = the two buffers as words. Same test as the receiver's clip(): alpha * baseAlpha >= cutoff.
// A pixelated / nearest draw (or oneTexel) reads one texel, a smooth one blends 4.
template <class TexelFn>
inline bool CutoutPasses(const uint32_t* table, const uint32_t* heap, TexelFn texel, uint32_t id, uint32_t prim, float b1, float b2, bool oneTexel = false)
{
    const uint32_t  part = id & kCutPartMask;
    oneTexel             = oneTexel || (id >> kCutPartBits) != 0u;
    const uint32_t* e    = table + (size_t)part * kCutEntryWords;
    if (e[2] == kCutNoTexture)
        return true;
    const uint32_t* tri = heap + e[0] + (size_t)prim * 3;
    float           uv[3][2];
    for (int k = 0; k < 3; ++k)
    {
        uv[k][0] = BitsFloat(heap[e[1] + tri[k] * 2]);
        uv[k][1] = BitsFloat(heap[e[1] + tri[k] * 2 + 1]);
    }
    const float u = uv[0][0] + (uv[1][0] - uv[0][0]) * b1 + (uv[2][0] - uv[0][0]) * b2;
    const float v = uv[0][1] + (uv[1][1] - uv[0][1]) * b1 + (uv[2][1] - uv[0][1]) * b2;
    const int   dw = (int)(e[3] & 0xFFFFu), dh = (int)(e[3] >> 16);
    const float a  = oneTexel ? NearestAlphaAt(texel, e[2], dw, dh, u, v) : AlphaAt(texel, e[2], dw, dh, u, v);
    return a * BitsFloat(e[5]) >= BitsFloat(e[4]);
}

} // namespace SparkyRt
