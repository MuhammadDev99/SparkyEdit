// RtShadows.cpp: see RtShadows.h. Generic Diligent interfaces only.
#include "RtShadows.h"
#include <unordered_map>
#include <cmath>
#include <algorithm>
#include "ShadowPerf.h"

#include <algorithm>
#include <chrono>
#include <cmath>
#include <cstring>
#include <string>

using namespace Diligent;

namespace SparkyRt
{

static uint64_t Fnv(uint64_t h, const void* data, size_t n)
{
    const unsigned char* p = static_cast<const unsigned char*>(data);
    for (size_t i = 0; i < n; ++i)
    {
        h ^= p[i];
        h *= 1099511628211ull;
    }
    return h;
}

bool RayTracedShadows::Init(IRenderDevice* device, IDeviceContext* ctx)
{
    Reset();
    if (!device || !ctx)
        return false;
    const RenderDeviceInfo& di = device->GetDeviceInfo();
    if (di.Type != RENDER_DEVICE_TYPE_D3D12 && di.Type != RENDER_DEVICE_TYPE_VULKAN)
    {
        Reason_ = "the renderer runs on Direct3D 11 (ray tracing needs Direct3D 12)";
        return false;
    }
    if (di.Features.RayTracing != DEVICE_FEATURE_STATE_ENABLED)
    {
        Reason_ = "the Direct3D 12 device was created without the ray tracing feature (the GPU or driver refused it)";
        return false; // BLAS / TLAS creation would fail
    }
    const auto& ad = device->GetAdapterInfo();
    if (ad.RayTracing.CapFlags == RAY_TRACING_CAP_FLAG_NONE || (ad.RayTracing.CapFlags & RAY_TRACING_CAP_FLAG_INLINE_RAY_TRACING) == 0)
    {
        Reason_ = "this GPU does not support inline ray tracing (DXR 1.1)";
        return false;
    }
    Dev_       = device;
    Ctx_       = ctx;
    Supported_ = true;
    return true;
}

void RayTracedShadows::Reset()
{
    Cut_.Reset();
    Geos_.clear();
    Warp_.clear();
    Scratch_.Release();
    ScratchSize_ = 0;
    InstanceBuf_.Release();
    InstanceBufSize_ = 0;
    Tlas_.Release();
    TlasCapacity_ = 0;
    Placeholder_.Release();
    DummyBlas_.Release();
    BuiltHashes_.clear();
    BuiltBoxes_.clear();
    Dirty_.clear();
    DirtyAll_   = true;
    BuiltValid_ = false;
    Stats_      = Stats{};
    Ctx_        = nullptr;
    Dev_.Release();
    Supported_ = false;
    ++Epoch_;
}

// ---- CutoutPool: the alpha data of the cut out parts (layout and shader reference: RtCutoutPack.h) ----

namespace
{
bool MakeRawBuffer(IRenderDevice* dev, const char* name, Uint64 bytes, RefCntAutoPtr<IBuffer>& out)
{
    BufferDesc bd;
    bd.Name              = name;
    bd.Usage             = USAGE_DEFAULT;
    bd.BindFlags         = BIND_SHADER_RESOURCE;
    bd.Mode              = BUFFER_MODE_RAW;
    bd.ElementByteStride = 4;
    bd.Size              = bytes;
    out.Release();
    dev->CreateBuffer(bd, nullptr, &out);
    return out != nullptr;
}

bool MakeAlphaArray(IRenderDevice* dev, int slices, RefCntAutoPtr<ITexture>& out)
{
    TextureDesc td;
    td.Name      = "Sparky cutout alpha";
    td.Type      = RESOURCE_DIM_TEX_2D_ARRAY;
    td.Width     = (Uint32)kCutSliceSize;
    td.Height    = (Uint32)kCutSliceSize;
    td.ArraySize = (Uint32)slices;
    td.MipLevels = 1;
    td.Format    = TEX_FORMAT_R8_UNORM;
    td.BindFlags = BIND_SHADER_RESOURCE;
    td.Usage     = USAGE_DEFAULT;
    out.Release();
    dev->CreateTexture(td, nullptr, &out);
    return out != nullptr;
}
} // namespace

// A table entry nobody wrote reads as "no texture": never looked up anyway (only parts that have an instance are), but defined
void CutoutPool::FillEmptyEntries(int from, int to)
{
    if (to <= from)
        return;
    std::vector<uint32_t> zeros((size_t)(to - from) * (size_t)kCutEntryWords, 0u);
    for (size_t e = 0; e < (size_t)(to - from); ++e)
        zeros[e * kCutEntryWords + 2] = kCutNoTexture;
    Ctx_->UpdateBuffer(Table_, (Uint64)from * kCutEntryWords * 4, (Uint64)zeros.size() * 4, zeros.data(), RESOURCE_STATE_TRANSITION_MODE_TRANSITION);
}

bool CutoutPool::Init(IRenderDevice* device, IDeviceContext* ctx)
{
    Reset();
    if (!device || !ctx)
        return false;
    Dev_ = device;
    Ctx_ = ctx;

    if (!MakeRawBuffer(Dev_, "Sparky cutout table", (Uint64)kCutInitialSlots * kCutEntryWords * 4, Table_))
    {
        Problem_ = "the cutout table could not be created";
        Reset();
        return false;
    }
    TableCap_ = kCutInitialSlots;
    FillEmptyEntries(0, TableCap_);

    if (!MakeRawBuffer(Dev_, "Sparky cutout heap", (Uint64)kCutInitialHeapWords * 4, Heap_))
    {
        Problem_ = "the cutout geometry heap could not be created";
        Reset();
        return false;
    }
    HeapCap_ = kCutInitialHeapWords;

    if (!MakeAlphaArray(Dev_, kCutInitialSlices, Alpha_))
    {
        Problem_ = "the cutout alpha texture could not be created";
        Reset();
        return false;
    }
    SliceCap_ = kCutInitialSlices;

    Slots_.assign((size_t)TableCap_, Slot{});
    Slices_.assign((size_t)SliceCap_, Slice{});
    HeapAlloc_.Init(0, HeapCap_);
    ++Epoch_;
    return true;
}

void CutoutPool::Reset()
{
    Table_.Release();
    Heap_.Release();
    Alpha_.Release();
    TableCap_ = 0;
    HeapCap_  = 0;
    SliceCap_ = 0;
    Slots_.clear();
    Slices_.clear();
    HeapAlloc_.Init(0, 0);
    Ctx_ = nullptr;
    Dev_.Release();
    ++Epoch_; // whatever was bound is gone
}

// The three Grow functions make the object bigger (twice the size, or what is needed), copy what it held, and swap it in. Epoch_ changes, so the host binds the new object everywhere
// before the next frame is drawn. The old object is kept alive by the commands and bindings still using it.
bool CutoutPool::GrowTable(int entries)
{
    int cap = std::max(TableCap_, 1);
    while (cap < entries)
        cap *= 2;
    RefCntAutoPtr<IBuffer> nb;
    if (!MakeRawBuffer(Dev_, "Sparky cutout table", (Uint64)cap * kCutEntryWords * 4, nb))
        return false;
    Ctx_->CopyBuffer(Table_, 0, RESOURCE_STATE_TRANSITION_MODE_TRANSITION, nb, 0, (Uint64)TableCap_ * kCutEntryWords * 4, RESOURCE_STATE_TRANSITION_MODE_TRANSITION);
    Table_ = nb;
    const int old = TableCap_;
    TableCap_     = cap;
    Slots_.resize((size_t)cap);
    FillEmptyEntries(old, cap);
    ++Epoch_;
    return true;
}

bool CutoutPool::GrowHeap(uint32_t needWords)
{
    const uint64_t want = (uint64_t)HeapCap_ + (uint64_t)std::max(needWords, 1u); // the new free tail alone holds the block
    uint64_t       cap  = std::max<uint64_t>(HeapCap_, 1u);
    while (cap < want)
        cap *= 2;
    cap = std::min<uint64_t>(cap, kCutMaxHeapWords);
    if (cap < want)
        return false;
    RefCntAutoPtr<IBuffer> nb;
    if (!MakeRawBuffer(Dev_, "Sparky cutout heap", cap * 4, nb))
        return false;
    Ctx_->CopyBuffer(Heap_, 0, RESOURCE_STATE_TRANSITION_MODE_TRANSITION, nb, 0, (Uint64)HeapCap_ * 4, RESOURCE_STATE_TRANSITION_MODE_TRANSITION);
    Heap_ = nb;
    HeapAlloc_.Grow(HeapCap_, (uint32_t)cap);
    HeapCap_ = (uint32_t)cap;
    ++Epoch_;
    return true;
}

bool CutoutPool::GrowSlices()
{
    if (SliceCap_ >= kCutMaxSlices)
        return false;
    const int              cap = std::min(std::max(SliceCap_, 1) * 2, kCutMaxSlices);
    RefCntAutoPtr<ITexture> nt;
    if (!MakeAlphaArray(Dev_, cap, nt))
        return false;
    for (int i = 0; i < SliceCap_; ++i)
        if (Slices_[(size_t)i].Refs > 0)
        {
            CopyTextureAttribs ca(Alpha_, RESOURCE_STATE_TRANSITION_MODE_TRANSITION, nt, RESOURCE_STATE_TRANSITION_MODE_TRANSITION);
            ca.SrcSlice = (Uint32)i;
            ca.DstSlice = (Uint32)i;
            Ctx_->CopyTexture(ca);
        }
    Alpha_ = nt;
    Slices_.resize((size_t)cap);
    SliceCap_ = cap;
    ++Epoch_;
    return true;
}

int CutoutPool::Parts() const
{
    int n = 0;
    for (const Slot& s : Slots_)
        n += s.Used ? 1 : 0;
    return n;
}

int CutoutPool::SlicesUsed() const
{
    int n = 0;
    for (const Slice& s : Slices_)
        n += s.Refs > 0 ? 1 : 0;
    return n;
}

void CutoutPool::ReleaseSlice(int s)
{
    if (s >= 0 && (size_t)s < Slices_.size() && Slices_[(size_t)s].Refs > 0 && --Slices_[(size_t)s].Refs == 0)
        Slices_[(size_t)s].Key = 0;
}

void CutoutPool::Clear(int slot)
{
    if (!Has(slot))
        return;
    Slot& s = Slots_[(size_t)slot];
    HeapAlloc_.Free(s.Off, s.Words);
    ReleaseSlice(s.Slice);
    s = Slot{};
}

bool CutoutPool::Set(int slot, const float* verts, int strideFloats, int vertexCount, const uint32_t* indices, int indexCount, const unsigned char* rgba, int texW, int texH, float baseAlpha, float cutoff)
{
    Problem_.clear();
    if (!Ready() || slot < 0 || slot >= (1 << kCutPartBits))
    {
        Problem_ = "part index out of range (the instance's custom id holds the index in 22 bits)";
        return false;
    }
    if (!verts || !indices || strideFloats < 8 || vertexCount < 3 || indexCount < 3)
    {
        Problem_ = "bad geometry";
        return false;
    }
    if (slot >= TableCap_ && !GrowTable(slot + 1))
    {
        Problem_ = "the cutout table could not grow (out of GPU memory)";
        return false;
    }
    Clear(slot);
    const bool textured = rgba && texW > 0 && texH > 0;
    if (!textured && baseAlpha < cutoff)
    {
        Problem_ = "the part is fully cut away (no texture, base alpha below the cut off)";
        return false;
    }

    // Heap block: indices, then UVs. A full heap doubles.
    std::vector<uint32_t> block;
    PackGeometry(verts, strideFloats, vertexCount, indices, indexCount, block);
    uint32_t off = 0;
    while (!HeapAlloc_.Alloc((uint32_t)block.size(), off))
        if (!GrowHeap((uint32_t)block.size()))
        {
            Problem_ = "the cutout geometry heap could not grow (out of GPU memory, or 2 GB of cut out geometry)";
            return false;
        }

    // Alpha slice (shared between parts with the same picture). No free slice: the array doubles.
    int      slice = -1, dw = 1, dh = 1;
    uint32_t sliceWord = kCutNoTexture;
    if (textured)
    {
        std::vector<uint8_t> a;
        AlphaFromRgba(rgba, texW, texH, kCutSliceSize, a, dw, dh);
        const uint64_t key = HashAlpha(a, dw, dh);
        for (int i = 0; i < SliceCap_ && slice < 0; ++i)
            if (Slices_[(size_t)i].Refs > 0 && Slices_[(size_t)i].Key == key)
                slice = i;
        if (slice >= 0)
            ++Slices_[(size_t)slice].Refs;
        else
        {
            for (int i = 0; i < SliceCap_ && slice < 0; ++i)
                if (Slices_[(size_t)i].Refs == 0)
                    slice = i;
            if (slice < 0)
            {
                const int firstNew = SliceCap_;
                if (!GrowSlices())
                {
                    HeapAlloc_.Free(off, (uint32_t)block.size());
                    Problem_ = "no room for another cutout picture (out of GPU memory, or 2048 different pictures)";
                    return false;
                }
                slice = firstNew;
            }
            Slices_[(size_t)slice].Key  = key;
            Slices_[(size_t)slice].Refs = 1;
            Box box{0, (Uint32)dw, 0, (Uint32)dh};
            TextureSubResData sub;
            sub.pData  = a.data();
            sub.Stride = (Uint64)dw;
            Ctx_->UpdateTexture(Alpha_, 0, (Uint32)slice, box, sub, RESOURCE_STATE_TRANSITION_MODE_TRANSITION, RESOURCE_STATE_TRANSITION_MODE_TRANSITION);
        }
        sliceWord = (uint32_t)slice;
    }

    Ctx_->UpdateBuffer(Heap_, (Uint64)off * 4, (Uint64)block.size() * 4, block.data(), RESOURCE_STATE_TRANSITION_MODE_TRANSITION);
    uint32_t entry[kCutEntryWords];
    WriteEntry(entry, off, off + (uint32_t)indexCount, sliceWord, dw, dh, cutoff, textured ? baseAlpha : 1.f);
    Ctx_->UpdateBuffer(Table_, (Uint64)slot * kCutEntryWords * 4, (Uint64)kCutEntryWords * 4, entry, RESOURCE_STATE_TRANSITION_MODE_TRANSITION);

    Slot& s = Slots_[(size_t)slot];
    s.Used  = true;
    s.Off   = off;
    s.Words = (uint32_t)block.size();
    s.Slice = textured ? slice : -1;
    return true;
}

bool RayTracedShadows::EnsureScratch(Uint64 size)
{
    if (Scratch_ && ScratchSize_ >= size)
        return true;
    Uint64 want = std::max<Uint64>(size, 1u << 20);
    want        = (want + 255) & ~Uint64(255);
    BufferDesc bd;
    bd.Name      = "Sparky RT scratch";
    bd.Usage     = USAGE_DEFAULT;
    bd.BindFlags = BIND_RAY_TRACING;
    bd.Size      = want;
    RefCntAutoPtr<IBuffer> b;
    Dev_->CreateBuffer(bd, nullptr, &b);
    if (!b)
        return false;
    Scratch_     = b;
    ScratchSize_ = want;
    return true;
}

// Builds `blas` (created here) from positions + indices, from scratch, now.
bool RayTracedShadows::BuildBlas(RefCntAutoPtr<IBottomLevelAS>& blas, const float* xyz, int vertexCount, const uint32_t* idx, int indexCount, bool dynamic, const char* name, bool opaque)
{
    if (!Supported_ || !xyz || !idx || vertexCount < 3 || indexCount < 3 || indexCount % 3 != 0)
        return false;
    (void)dynamic;

    RefCntAutoPtr<IBuffer> vb, ib;
    {
        BufferDesc bd;
        bd.Name      = "Sparky RT vertices";
        bd.Usage     = USAGE_DEFAULT;
        bd.BindFlags = BIND_RAY_TRACING;
        bd.Size      = (Uint64)vertexCount * 12;
        Dev_->CreateBuffer(bd, nullptr, &vb);
        bd.Name = "Sparky RT indices";
        bd.Size = (Uint64)indexCount * 4;
        Dev_->CreateBuffer(bd, nullptr, &ib);
    }
    if (!vb || !ib)
        return false;
    Ctx_->UpdateBuffer(vb, 0, (Uint64)vertexCount * 12, xyz, RESOURCE_STATE_TRANSITION_MODE_TRANSITION);
    Ctx_->UpdateBuffer(ib, 0, (Uint64)indexCount * 4, idx, RESOURCE_STATE_TRANSITION_MODE_TRANSITION);

    BLASTriangleDesc td;
    td.GeometryName         = "g";
    td.MaxVertexCount       = (Uint32)vertexCount;
    td.VertexValueType      = VT_FLOAT32;
    td.VertexComponentCount = 3;
    td.MaxPrimitiveCount    = (Uint32)(indexCount / 3);
    td.IndexType            = VT_UINT32;

    BottomLevelASDesc ad;
    ad.Name          = name;
    ad.pTriangles    = &td;
    ad.TriangleCount = 1;
    ad.Flags         = RAYTRACING_BUILD_AS_PREFER_FAST_TRACE;

    RefCntAutoPtr<IBottomLevelAS> fresh;
    Dev_->CreateBLAS(ad, &fresh);
    if (!fresh)
        return false;
    const ScratchBufferSizes ss = fresh->GetScratchBufferSizes();
    if (!EnsureScratch(std::max(ss.Build, ss.Update)))
        return false;

    BLASBuildTriangleData tri;
    tri.GeometryName         = "g";
    tri.pVertexBuffer        = vb;
    tri.VertexStride         = 12;
    tri.VertexOffset         = 0;
    tri.VertexCount          = (Uint32)vertexCount;
    tri.VertexValueType      = VT_FLOAT32;
    tri.VertexComponentCount = 3;
    tri.PrimitiveCount       = (Uint32)(indexCount / 3);
    tri.pIndexBuffer         = ib;
    tri.IndexOffset          = 0;
    tri.IndexType            = VT_UINT32;
    tri.Flags                = opaque ? RAYTRACING_GEOMETRY_FLAG_OPAQUE : RAYTRACING_GEOMETRY_FLAG_NONE; // not opaque: the shader gets a candidate hit and tests the alpha

    BuildBLASAttribs ba;
    ba.pBLAS                       = fresh;
    ba.BLASTransitionMode          = RESOURCE_STATE_TRANSITION_MODE_TRANSITION;
    ba.GeometryTransitionMode      = RESOURCE_STATE_TRANSITION_MODE_TRANSITION;
    ba.pTriangleData               = &tri;
    ba.TriangleDataCount           = 1;
    ba.pScratchBuffer              = Scratch_;
    ba.ScratchBufferTransitionMode = RESOURCE_STATE_TRANSITION_MODE_TRANSITION;
    Ctx_->BuildBLAS(ba);
    blas = fresh;
    return true;
}

bool RayTracedShadows::SetGeometry(int id, const float* verts, int strideFloats, int vertexCount, const uint32_t* indices, int indexCount, bool keepCpu, bool alphaTested)
{
    if (!Supported_ || id < 0 || id > 100000 || !verts || strideFloats < 3 || vertexCount < 3)
        return false;
    std::vector<float> pos((size_t)vertexCount * 3);
    for (int i = 0; i < vertexCount; ++i)
        for (int k = 0; k < 3; ++k)
            pos[(size_t)i * 3 + (size_t)k] = verts[(size_t)i * (size_t)strideFloats + (size_t)k];

    RefCntAutoPtr<IBottomLevelAS> blas;
    if (!BuildBlas(blas, pos.data(), vertexCount, indices, indexCount, false, alphaTested ? "Sparky RT mesh (alpha tested)" : "Sparky RT mesh", !alphaTested))
        return false;
    if ((size_t)id >= Geos_.size())
        Geos_.resize((size_t)id + 1);
    Geo& g       = Geos_[(size_t)id];
    g.Blas       = blas;
    g.VertexCount = vertexCount;
    g.IndexCount  = indexCount;
    g.Gen         = ++GenCounter_;
    g.HasBounds   = false;
    {
        float lo[3] = {1e30f, 1e30f, 1e30f}, hi[3] = {-1e30f, -1e30f, -1e30f};
        bool  fin   = true;
        for (int i = 0; i < vertexCount && fin; ++i)
            for (int k = 0; k < 3; ++k)
            {
                const float v = pos[(size_t)i * 3 + (size_t)k];
                if (!std::isfinite(v))
                {
                    fin = false;
                    break;
                }
                lo[k] = std::min(lo[k], v);
                hi[k] = std::max(hi[k], v);
            }
        if (fin)
        {
            for (int k = 0; k < 3; ++k)
            {
                g.BMin[k] = lo[k];
                g.BMax[k] = hi[k];
            }
            g.HasBounds = true;
        }
    }
    if (keepCpu)
    {
        g.Pos = std::move(pos);
        g.Idx.assign(indices, indices + indexCount);
    }
    else
    {
        g.Pos.clear();
        g.Idx.clear();
    }
    BuiltValid_ = false;
    return true;
}

void RayTracedShadows::ReleaseGeometry(int id)
{
    if (id < 0 || (size_t)id >= Geos_.size())
        return;
    Geos_[(size_t)id] = Geo{};
    BuiltValid_       = false;
}

// Word wise hash (8 bytes per step) of the instances: the same job as Fnv, ~8x fewer multiplies. This runs for every caster every frame (the TLAS "unchanged?" test), and the result is only
// ever compared with the hashes of the built TLAS in memory, so the value itself does not matter, only that a changed matrix / geometry / custom id / warp changes it.
static uint64_t HashWords(uint64_t h, const void* data, size_t n)
{
    const unsigned char* p = static_cast<const unsigned char*>(data);
    size_t               i = 0;
    for (; i + 8 <= n; i += 8)
    {
        uint64_t v;
        std::memcpy(&v, p + i, 8);
        h = (h ^ v) * 0x9E3779B97F4A7C15ull;
        h ^= h >> 29;
    }
    if (i < n)
    {
        uint64_t v = 0;
        std::memcpy(&v, p + i, n - i);
        h = (h ^ v) * 0x9E3779B97F4A7C15ull;
        h ^= h >> 29;
    }
    return h;
}

uint64_t RayTracedShadows::HashInstance(const Instance& i)
{
    uint64_t h = 1469598103934665603ull;
    h          = HashWords(h, &i.Geometry, sizeof(i.Geometry));
    h          = HashWords(h, i.Model.m, sizeof(i.Model.m));
    h          = HashWords(h, &i.Custom, sizeof(i.Custom));
    const unsigned char w = i.Warped ? 1 : 0;
    h                     = HashWords(h, &w, 1);
    if (i.Warped)
        h = HashWords(h, i.Warp, sizeof(i.Warp));
    return h;
}

// World space box of an instance (the 8 corners of its local box through the world matrix). A corner pinned cube / sphere uses the 8 pinned corners instead (the deformed mesh stays
// inside their hull). false: the geometry has no bounds, the instance cannot be boxed.
bool RayTracedShadows::InstanceBox(const Instance& in, DirtyBox& out) const
{
    if (in.Geometry < 0 || (size_t)in.Geometry >= Geos_.size())
        return false;
    const Geo& g = Geos_[(size_t)in.Geometry];
    if (!g.HasBounds)
        return false;
    const float* M = in.Model.m;
    float        lo[3] = {1e30f, 1e30f, 1e30f}, hi[3] = {-1e30f, -1e30f, -1e30f};
    const bool   pinned = in.Warped && !g.Pos.empty(); // only a cube / sphere is really deformed (WarpedBlas)
    for (int c = 0; c < 8; ++c)
    {
        float x, y, z;
        if (pinned)
        {
            x = in.Warp[c][0];
            y = in.Warp[c][1];
            z = in.Warp[c][2];
        }
        else
        {
            x = (c & 1) ? g.BMax[0] : g.BMin[0];
            y = (c & 2) ? g.BMax[1] : g.BMin[1];
            z = (c & 4) ? g.BMax[2] : g.BMin[2];
        }
        const float w[3] = {x * M[0] + y * M[4] + z * M[8] + M[12], x * M[1] + y * M[5] + z * M[9] + M[13], x * M[2] + y * M[6] + z * M[10] + M[14]};
        for (int k = 0; k < 3; ++k)
        {
            if (!std::isfinite(w[k]))
                return false;
            lo[k] = std::min(lo[k], w[k]);
            hi[k] = std::max(hi[k], w[k]);
        }
    }
    for (int k = 0; k < 3; ++k)
    {
        out.Min[k] = lo[k];
        out.Max[k] = hi[k];
    }
    return true;
}

// What differs between the TLAS as it was built and the one about to be built: every instance whose hash has no partner on the other side (moved, appeared, went) contributes its box
// (the new place for a new one, the old place for an old one: a shadow has to vanish where the object was). Equal hashes pair up in any order, so inserting / removing a draw does not
// shift everything. More than 2048 movers, an unknown box or no previous build: DirtyAll. Otherwise the boxes are merged down to kMaxDirtyBoxes by a coarse grid.
void RayTracedShadows::ComputeDirty(const std::vector<const Instance*>& live, const std::vector<uint64_t>& hashes, std::vector<DirtyBox>& newBoxes, bool& boxesOk)
{
    Dirty_.clear();
    DirtyAll_ = true;
    newBoxes.assign(live.size(), DirtyBox{});
    boxesOk = true;
    for (size_t k = 0; k < live.size(); ++k)
        if (!InstanceBox(*live[k], newBoxes[k]))
        {
            boxesOk = false;
            break;
        }
    if (!boxesOk || !BuiltValid_ || BuiltBoxes_.size() != BuiltHashes_.size() || BuiltHashes_.empty())
        return;

    std::unordered_map<uint64_t, int> left; // old instances per hash that found no partner yet
    left.reserve(BuiltHashes_.size() * 2);
    for (uint64_t h : BuiltHashes_)
        ++left[h];
    std::vector<DirtyBox> raw;
    for (size_t k = 0; k < hashes.size(); ++k)
    {
        auto it = left.find(hashes[k]);
        if (it != left.end() && it->second > 0)
            --it->second; // an identical instance existed before: unchanged
        else
        {
            raw.push_back(newBoxes[k]);
            if (raw.size() > 2048)
                return;
        }
    }
    for (size_t k = 0; k < BuiltHashes_.size(); ++k)
    {
        auto it = left.find(BuiltHashes_[k]);
        if (it != left.end() && it->second > 0)
        {
            --it->second; // this old instance has no partner now: it moved or went
            raw.push_back(BuiltBoxes_[k]);
            if (raw.size() > 2048)
                return;
        }
    }
    DirtyAll_ = false;
    // Merge overlapping boxes that occupy nearly the same space (e.g. a rotating part's old+new box, or co-located foliage layers)
    // without merging a narrow trunk with a wide canopy into a bloated box that marks empty air as dirty.
    if (raw.size() > 1 && raw.size() <= 128)
    {
        auto boxVol = [](const DirtyBox& x) {
            return std::max(1e-4f, x.Max[0] - x.Min[0]) * std::max(1e-4f, x.Max[1] - x.Min[1]) * std::max(1e-4f, x.Max[2] - x.Min[2]);
        };
        bool mergedAny = true;
        while (mergedAny && raw.size() > 1)
        {
            mergedAny = false;
            for (size_t i = 0; i < raw.size(); ++i)
            {
                for (size_t j = i + 1; j < raw.size(); )
                {
                    const DirtyBox& a = raw[i];
                    const DirtyBox& b = raw[j];
                    if (a.Min[0] <= b.Max[0] && a.Max[0] >= b.Min[0] &&
                        a.Min[1] <= b.Max[1] && a.Max[1] >= b.Min[1] &&
                        a.Min[2] <= b.Max[2] && a.Max[2] >= b.Min[2])
                    {
                        DirtyBox u;
                        for (int k = 0; k < 3; ++k)
                        {
                            u.Min[k] = std::min(a.Min[k], b.Min[k]);
                            u.Max[k] = std::max(a.Max[k], b.Max[k]);
                        }
                        if (boxVol(u) <= 1.25f * std::max(boxVol(a), boxVol(b)))
                        {
                            raw[i] = u;
                            raw[j] = raw.back();
                            raw.pop_back();
                            mergedAny = true;
                            continue;
                        }
                    }
                    ++j;
                }
            }
        }
    }
    constexpr int kTargetDirtyBoxes = 4; // keep the per-pixel shader loop short (<= 4 tight boxes)
    if ((int)raw.size() <= kTargetDirtyBoxes)
    {
        Dirty_ = std::move(raw);
        return;
    }
    // Too many for the shader's fast loop: merge by a grid whose cell doubles until at most kTargetDirtyBoxes cells are occupied (a merged box is the union of its members: conservative)
    float lo[3] = {1e30f, 1e30f, 1e30f}, hi[3] = {-1e30f, -1e30f, -1e30f};
    for (const DirtyBox& b : raw)
        for (int k = 0; k < 3; ++k)
        {
            lo[k] = std::min(lo[k], 0.5f * (b.Min[k] + b.Max[k]));
            hi[k] = std::max(hi[k], 0.5f * (b.Min[k] + b.Max[k]));
        }
    const float extent = std::max(1e-3f, std::max(hi[0] - lo[0], std::max(hi[1] - lo[1], hi[2] - lo[2])));
    float       cell   = extent / 64.f;
    for (int iter = 0; iter < 16; ++iter, cell *= 2.f)
    {
        std::unordered_map<uint64_t, DirtyBox> cells;
        cells.reserve(raw.size());
        bool ok = true;
        for (const DirtyBox& b : raw)
        {
            int64_t q[3];
            for (int k = 0; k < 3; ++k)
                q[k] = (int64_t)std::floor((0.5f * (b.Min[k] + b.Max[k]) - lo[k]) / cell);
            const uint64_t key = ((uint64_t)q[0] * 73856093ull) ^ ((uint64_t)q[1] * 19349663ull) ^ ((uint64_t)q[2] * 83492791ull);
            auto           it  = cells.find(key);
            if (it == cells.end())
            {
                if ((int)cells.size() >= kTargetDirtyBoxes)
                {
                    ok = false;
                    break;
                }
                cells.emplace(key, b);
            }
            else
                for (int k = 0; k < 3; ++k)
                {
                    it->second.Min[k] = std::min(it->second.Min[k], b.Min[k]);
                    it->second.Max[k] = std::max(it->second.Max[k], b.Max[k]);
                }
        }
        if (ok)
        {
            for (auto& kv : cells)
                Dirty_.push_back(kv.second);
            return;
        }
    }
    DirtyAll_ = true; // could not be merged (cannot happen: the last cell holds everything), be safe
    Dirty_.clear();
}

// A BLAS for a corner pinned cube / sphere: the same trilinear bend as the mesh vertex shader (kMeshVS), applied to the stored positions.
IBottomLevelAS* RayTracedShadows::WarpedBlas(const Instance& inst, size_t& cursor, uint64_t pinHash)
{
    if ((size_t)inst.Geometry >= Geos_.size())
        return nullptr;
    const Geo& g = Geos_[(size_t)inst.Geometry];
    if (!g.Blas || g.Pos.empty() || g.Idx.empty())
        return g.Blas; // cannot be deformed (an imported part): casts its plain shape

    if (cursor >= Warp_.size())
        Warp_.resize(cursor + 1);
    WarpSlot& s = Warp_[cursor++];
    s.Used      = true;
    const uint64_t key = pinHash ^ ((uint64_t)g.Gen << 32);
    if (s.Blas && s.Geometry == inst.Geometry && s.Hash == key)
        return s.Blas;

    std::vector<float> out(g.Pos.size());
    const float(*W)[3] = inst.Warp;
    for (size_t v = 0; v < g.Pos.size() / 3; ++v)
    {
        const float x = g.Pos[v * 3], y = g.Pos[v * 3 + 1], z = g.Pos[v * 3 + 2];
        const float a = x + 0.5f, b = 0.5f - y, c = z + 0.5f;
        const float ia = 1.f - a, ib = 1.f - b;
        for (int k = 0; k < 3; ++k)
        {
            const float front = ia * ib * W[0][k] + a * ib * W[1][k] + a * b * W[2][k] + ia * b * W[3][k];
            const float back  = ia * ib * W[4][k] + a * ib * W[5][k] + a * b * W[6][k] + ia * b * W[7][k];
            out[v * 3 + (size_t)k] = back + (front - back) * c;
        }
    }
    RefCntAutoPtr<IBottomLevelAS> blas;
    if (!BuildBlas(blas, out.data(), (int)(out.size() / 3), g.Idx.data(), (int)g.Idx.size(), true, "Sparky RT warped"))
        return g.Blas;
    s.Blas     = blas;
    s.Geometry = inst.Geometry;
    s.Hash     = key;
    return s.Blas;
}

// The ONE TLAS of this renderer. It is created once with a fixed capacity and from then on only rebuilt: the receivers' mutable `g_SunTLAS` variables are bound to it once
// (a mutable variable ignores a rebind), so replacing the object would leave every binding made before pointing at the old one.
bool RayTracedShadows::EnsureTlas(Uint32 count)
{
    if (!Tlas_ && !PlaceholderTlas())
        return false;
    return count <= TlasCapacity_;
}

static void FillTransform(const Mat4& M, InstanceMatrix& out)
{
    // System.Numerics: world = v * M (row vector). DXR wants world = A * v with A 3x4: A[r][c] = M[c][r], translation = M[3][r]
    for (int r = 0; r < 3; ++r)
    {
        for (int c = 0; c < 3; ++c)
            out.data[r][c] = M.m[c * 4 + r];
        out.data[r][3] = M.m[12 + r];
    }
}

bool RayTracedShadows::Update(const std::vector<Instance>& instances)
{
    Stats_ = Stats{};
    Dirty_.clear();
    DirtyAll_ = true;
    if (!Supported_)
        return false;
    const auto t0 = std::chrono::steady_clock::now();
    SparkyPerf::Lap perf(SparkyPerf::TlasHashCheck); // nanosecond phases (ShadowPerf.h); an early return ends the running phase

    {
        SparkyPerf::FineScoped perfWr(SparkyPerf::TlasWarpReset);
        for (WarpSlot& s : Warp_)
            s.Used = false;
    }

    SparkyPerf::FineScoped perfHash(SparkyPerf::TlasHashInstances);
    // Pass 1: which instances can be traced, and their hashes (geometry generation mixed in so a replaced mesh rebuilds the TLAS)
    std::vector<const Instance*> live;
    std::vector<uint64_t>        hashes;
    live.reserve(instances.size());
    for (const Instance& i : instances)
    {
        if (!HasGeometry(i.Geometry))
            continue;
        live.push_back(&i);
        uint64_t h = HashInstance(i);
        const uint32_t gen = Geos_[(size_t)i.Geometry].Gen;
        hashes.push_back(Fnv(h, &gen, sizeof(gen)));
    }
    perfHash.Stop();
    if (!Tlas_ && !PlaceholderTlas())
        return false;
    if (live.size() > TlasCapacity_) // more casters than the fixed TLAS holds: the rest cast no ray traced shadow
    {
        live.resize(TlasCapacity_);
        hashes.resize(TlasCapacity_);
    }
    Stats_.Instances = (int)live.size();
    if (live.empty())
    {
        BuiltValid_ = false;
        BuiltBoxes_.clear();
        return false;
    }

    // Unchanged: keep the TLAS as it is (an orbiting camera or a paused frame costs nothing here)
    bool unchanged;
    {
        SparkyPerf::FineScoped perfCmp(SparkyPerf::TlasUnchangedCompare);
        unchanged = BuiltValid_ && Tlas_ && hashes == BuiltHashes_;
    }
    if (unchanged)
    {
        for (WarpSlot& s : Warp_)
            s.Used = true; // keep the warped copies the built TLAS still points at
        Stats_.Geometries = (int)Geos_.size();
        return true;
    }

    perf.To(SparkyPerf::TlasEnsure);
    if (!EnsureTlas((Uint32)live.size()))
        return false;
    // What moved since the last build (the shadow mask re traces only the pixels that can see it): only on the frames the TLAS is rebuilt
    std::vector<DirtyBox> newBoxes;
    bool                  boxesOk = false;
    ComputeDirty(live, hashes, newBoxes, boxesOk);

    perf.To(SparkyPerf::TlasInstanceData);
    std::vector<TLASBuildInstanceData> data(live.size());
    std::vector<std::string>           names(live.size());
    size_t                             cursor = 0;
    for (size_t k = 0; k < live.size(); ++k)
    {
        const Instance& in = *live[k];
        IBottomLevelAS* blas;
        if (in.Warped)
        {
            SparkyPerf::FineScoped perfWarp(SparkyPerf::TlasWarpedBlas);
            blas = WarpedBlas(in, cursor, hashes[k]);
        }
        else
            blas = Geos_[(size_t)in.Geometry].Blas.RawPtr();
        if (!blas)
            blas = Geos_[(size_t)in.Geometry].Blas.RawPtr();
        names[k]               = "i" + std::to_string(k);
        data[k].InstanceName   = names[k].c_str();
        data[k].pBLAS          = blas;
        FillTransform(in.Model, data[k].Transform);
        data[k].CustomId = (Uint32)in.Custom; // what the shader's candidate hit reports as InstanceID(): the cut out part's index in the CutoutPool
        data[k].Mask     = 0xFF;
        data[k].Flags    = RAYTRACING_INSTANCE_TRIANGLE_FACING_CULL_DISABLE; // two sided: shadows come from open surfaces seen from either side
    }
    Stats_.WarpedBlas = (int)cursor;
    // Warped slots not used any more are freed
    for (size_t s = cursor; s < Warp_.size(); ++s)
        Warp_[s] = WarpSlot{};

    perf.To(SparkyPerf::TlasBuildCall);
    BuildTLASAttribs ta;
    ta.pTLAS                        = Tlas_;
    ta.pInstances                   = data.data();
    ta.InstanceCount                = (Uint32)data.size();
    ta.HitGroupStride               = 1;
    ta.BindingMode                  = HIT_GROUP_BINDING_MODE_PER_GEOMETRY;
    ta.TLASTransitionMode           = RESOURCE_STATE_TRANSITION_MODE_TRANSITION;
    ta.BLASTransitionMode           = RESOURCE_STATE_TRANSITION_MODE_TRANSITION;
    ta.pInstanceBuffer              = InstanceBuf_;
    ta.InstanceBufferTransitionMode = RESOURCE_STATE_TRANSITION_MODE_TRANSITION;
    ta.pScratchBuffer               = Scratch_;
    ta.ScratchBufferTransitionMode  = RESOURCE_STATE_TRANSITION_MODE_TRANSITION;
    {
        SparkyPerf::FineScoped perfApi(SparkyPerf::TlasBuildApi);
        Ctx_->BuildTLAS(ta);
    }

    BuiltHashes_ = hashes;
    BuiltBoxes_  = boxesOk ? std::move(newBoxes) : std::vector<DirtyBox>{};
    BuiltValid_  = true;
    Stats_.Rebuilt    = true;
    Stats_.Geometries = (int)Geos_.size() + (int)cursor;
    Stats_.BuildMs    = std::chrono::duration<double, std::milli>(std::chrono::steady_clock::now() - t0).count();
    return true;
}

ITopLevelAS* RayTracedShadows::PlaceholderTlas()
{
    if (Tlas_)
        return Tlas_;
    if (!Supported_)
        return nullptr;
    if (!DummyBlas_)
    {
        const float    v[9] = {0.f, 0.f, 0.f, 1.f, 0.f, 0.f, 0.f, 1.f, 0.f};
        const uint32_t i[3] = {0, 1, 2};
        if (!BuildBlas(DummyBlas_, v, 3, i, 3, false, "Sparky RT dummy"))
            return nullptr;
    }
    TopLevelASDesc td;
    td.Name             = "Sparky RT TLAS";
    td.MaxInstanceCount = kTlasCapacity;
    td.Flags            = RAYTRACING_BUILD_AS_PREFER_FAST_TRACE;
    RefCntAutoPtr<ITopLevelAS> t;
    Dev_->CreateTLAS(td, &t);
    if (!t)
        return nullptr;
    const ScratchBufferSizes ss = t->GetScratchBufferSizes();
    if (!EnsureScratch(std::max(ss.Build, ss.Update)))
        return nullptr;
    const Uint64 ibSize = (Uint64)TLAS_INSTANCE_DATA_SIZE * kTlasCapacity;
    BufferDesc   bd;
    bd.Name      = "Sparky RT instances";
    bd.Usage     = USAGE_DEFAULT;
    bd.BindFlags = BIND_RAY_TRACING;
    bd.Size      = ibSize;
    RefCntAutoPtr<IBuffer> ib;
    Dev_->CreateBuffer(bd, nullptr, &ib);
    if (!ib)
        return nullptr;

    // Built once with one instance that is never hit, so the object is valid to bind and trace before the first real frame
    TLASBuildInstanceData inst;
    inst.InstanceName = "p";
    inst.pBLAS        = DummyBlas_;
    inst.Mask         = 0;
    BuildTLASAttribs ta;
    ta.pTLAS                        = t;
    ta.pInstances                   = &inst;
    ta.InstanceCount                = 1;
    ta.TLASTransitionMode           = RESOURCE_STATE_TRANSITION_MODE_TRANSITION;
    ta.BLASTransitionMode           = RESOURCE_STATE_TRANSITION_MODE_TRANSITION;
    ta.pInstanceBuffer              = ib;
    ta.InstanceBufferTransitionMode = RESOURCE_STATE_TRANSITION_MODE_TRANSITION;
    ta.pScratchBuffer               = Scratch_;
    ta.ScratchBufferTransitionMode  = RESOURCE_STATE_TRANSITION_MODE_TRANSITION;
    Ctx_->BuildTLAS(ta);

    InstanceBuf_     = ib;
    InstanceBufSize_ = ibSize;
    Tlas_            = t;
    Placeholder_     = t;
    TlasCapacity_    = kTlasCapacity;
    BuiltValid_      = false;
    return Tlas_;
}

} // namespace SparkyRt
