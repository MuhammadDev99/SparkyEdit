// RtShadows: the acceleration structures behind the RAY TRACED SUN SHADOW.
//
// Shadows are ray traced only: there is no shadow map. With inline ray tracing (DXR 1.1 on D3D12: RTX / RDNA2 and newer) the receiver's pixel shader asks the GPU's
// ray tracing hardware directly "is there anything between this point and the sun?" (RayQuery::TraceRayInline). That needs a world the hardware can trace:
//
//     one BOTTOM LEVEL structure (BLAS) per mesh   : the cube, the sphere and every imported model part, built ONCE when the geometry is uploaded
//     one TOP LEVEL structure (TLAS) per frame     : one instance per shadow caster (BLAS + the object's world matrix); rebuilt only when a caster moved / appeared / went
//
// A corner pinned (warped) caster is not an affine copy of its mesh, so it gets a BLAS of its own, rebuilt from the deformed vertices when its pin changes.
// Only the built-in cube / sphere can be pinned this way (their vertices are kept on the CPU); an imported model part that is corner pinned casts its un-pinned shape.
//
// This file and RtShadows.cpp use only Diligent's generic interfaces (IRenderDevice::CreateBLAS / IDeviceContext::BuildBLAS ...): no Windows, no D3D12 headers.
// Supported() is false on D3D11 / old GPUs: the renderer then draws the scene lit but without shadows (there is no shadow map to fall back to).
#pragma once

#include <cstdint>
#include <string>
#include <vector>

#include "RtCutoutPack.h"
#include "SceneMath.h"

#include "Graphics/GraphicsEngine/interface/RenderDevice.h"
#include "Graphics/GraphicsEngine/interface/DeviceContext.h"
#include "Graphics/GraphicsEngine/interface/BottomLevelAS.h"
#include "Graphics/GraphicsEngine/interface/TopLevelAS.h"
#include "Common/interface/RefCntAutoPtr.hpp"

namespace SparkyRt
{

// One shadow caster as the TLAS sees it
struct Instance
{
    int   Geometry = -1;   // mesh id: 0 cube, 1 sphere, 2 + n imported model part n (the id SetGeometry was given)
    int   Custom = 0;      // the TLAS instance's custom id: for an alpha tested (cut out) part CustomId(its index in CutoutPool, the draw's texture filter) (RtCutoutPack.h)
    Mat4  Model{};         // world matrix (System.Numerics convention: row vectors, translation in m[12..14])
    bool  Warped = false;  // corner pinned: Warp = where the 8 box corners end up (mesh space); only the cube / sphere are really deformed
    float Warp[8][3] = {};
};

// A world space box that changed between two TLAS builds: the old and the new place of every instance that moved, appeared or went (merged down to kMaxDirtyBoxes).
// The shadow mask pass uses them to re trace only the pixels whose rays can cross one of them.
constexpr int kMaxDirtyBoxes = 32;
struct DirtyBox
{
    float Min[3] = {0.f, 0.f, 0.f};
    float Max[3] = {0.f, 0.f, 0.f};
};

struct Stats
{
    int    Instances = 0;     // instances in the TLAS
    int    Geometries = 0;    // BLAS in existence (shared meshes + warped copies)
    int    WarpedBlas = 0;    // warped copies used this frame
    bool   Rebuilt = false;   // the TLAS was rebuilt this frame
    double BuildMs = 0.0;     // CPU time of the update
};

// The alpha data of the cut out parts (grass sprites, leaves, fences), for the ray query shader: it gets a candidate hit on a non opaque triangle and must decide whether the
// texel the ray crossed is solid. Three objects (table, heap, alpha) that start small and DOUBLE when full, so there is no limit on how many cut out parts a scene can hold.
// Growing replaces an object: Epoch() changes and the host binds the new ones to every receiver (see RtCutoutPack.h for the layout and the reference of the shader).
class CutoutPool
{
public:
    bool Init(Diligent::IRenderDevice* device, Diligent::IDeviceContext* ctx);
    void Reset();
    bool Ready() const { return Table_ && Heap_ && Alpha_; }

    // Registers part `slot` (the renderer's model part index): its indices and UVs (verts: strideFloats floats per vertex, uv at floats 6 and 7) and its alpha
    // (rgba: straight alpha, row 0 = top, null = no texture, every hit counts). Replaces what the slot held. The pool grows as needed; false only when the GPU has no memory left
    // for it or a hardware end is reached (see RtCutoutPack.h): the part is not traced.
    bool Set(int slot, const float* verts, int strideFloats, int vertexCount, const uint32_t* indices, int indexCount, const unsigned char* rgba, int texW, int texH, float baseAlpha, float cutoff);
    void Clear(int slot);
    bool Has(int slot) const { return slot >= 0 && (size_t)slot < Slots_.size() && Slots_[(size_t)slot].Used; }

    Diligent::IBuffer*  Table() const { return Table_; } // g_CutTable
    Diligent::IBuffer*  Heap() const { return Heap_; }   // g_CutData
    Diligent::ITexture* Alpha() const { return Alpha_; } // g_CutAlpha
    uint32_t            Epoch() const { return Epoch_; } // changes whenever one of the three objects was replaced by a bigger one: bind them again everywhere
    int                 Parts() const;
    int                 SlicesUsed() const;
    uint32_t            HeapFreeWords() const { return HeapAlloc_.FreeWords(); }
    const std::string&  Problem() const { return Problem_; } // why the last Set said no

private:
    struct Slot
    {
        bool     Used = false;
        uint32_t Off = 0, Words = 0;
        int      Slice = -1; // -1: no texture
    };
    struct Slice
    {
        uint64_t Key  = 0;
        int      Refs = 0;
    };
    void ReleaseSlice(int s);
    bool GrowTable(int entries);
    bool GrowHeap(uint32_t needWords);
    bool GrowSlices();
    void FillEmptyEntries(int from, int to);

    Diligent::RefCntAutoPtr<Diligent::IRenderDevice>  Dev_;
    Diligent::IDeviceContext*                         Ctx_ = nullptr;
    Diligent::RefCntAutoPtr<Diligent::IBuffer>        Table_;
    Diligent::RefCntAutoPtr<Diligent::IBuffer>        Heap_;
    Diligent::RefCntAutoPtr<Diligent::ITexture>       Alpha_;
    int                                               TableCap_ = 0;   // entries the table holds
    uint32_t                                          HeapCap_ = 0;    // words the heap holds
    int                                               SliceCap_ = 0;   // slices the alpha array holds
    uint32_t                                          Epoch_ = 1;
    std::vector<Slot>                                 Slots_;
    std::vector<Slice>                                Slices_;
    WordAllocator                                     HeapAlloc_;
    std::string                                       Problem_;
};

class RayTracedShadows
{
public:
    // Looks at the device: false (and Supported() == false) when it cannot trace rays from a pixel shader (inline ray tracing, DXR tier 1.1)
    bool Init(Diligent::IRenderDevice* device, Diligent::IDeviceContext* ctx);
    bool Supported() const { return Supported_; }
    // Why Init said no (empty when it said yes)
    const std::string& Reason() const { return Reason_; }

    // Uploads the geometry of mesh `id` and builds its BLAS right now (outside any render pass, on the immediate context).
    // verts: vertexCount vertices of strideFloats floats each, the position (x, y, z) first. indices: a triangle list.
    // keepCpu: keep the positions so that corner pinned instances of this mesh can be deformed (the cube and the sphere). Replaces the geometry of `id` if it exists.
    // alphaTested: a cut out part. Its BLAS is not opaque, so the ray query stops at every candidate triangle and the shader decides (CutoutPool).
    bool SetGeometry(int id, const float* verts, int strideFloats, int vertexCount, const uint32_t* indices, int indexCount, bool keepCpu, bool alphaTested = false);
    void ReleaseGeometry(int id);
    bool HasGeometry(int id) const { return id >= 0 && (size_t)id < Geos_.size() && Geos_[(size_t)id].Blas; }

    // This frame's casters. Rebuilds the TLAS only when the list differs from the one it was built from. Returns true when Tlas() can be traced
    // (false: nothing to trace, or a build failed: the renderer then draws no ray traced shadow this frame).
    bool Update(const std::vector<Instance>& instances);

    // The TLAS to bind to the receivers' `g_SunTLAS`. Null until the first successful Update.
    Diligent::ITopLevelAS* Tlas() const { return Tlas_; }
    // Changes whenever the TLAS OBJECT was replaced (it grew): the host must bind it again everywhere
    uint32_t TlasEpoch() const { return Epoch_ + Cut_.Epoch(); } // the cut out pool counts too: its objects are bound next to the TLAS
    // A TLAS object that is always valid (one disabled instance) so a shader resource variable can be bound before the first real frame
    Diligent::ITopLevelAS* PlaceholderTlas();

    // The alpha data of the cut out parts: created once (false: no memory), then filled (and grown) by Cutouts().Set as parts are uploaded
    bool        InitCutouts() { return Supported_ && Cut_.Init(Dev_, Ctx_); }
    CutoutPool& Cutouts() { return Cut_; }

    const Stats& LastStats() const { return Stats_; }
    // What changed in the TLAS this frame (valid when LastStats().Rebuilt). DirtyAll: too much / unknown (first build, a replaced mesh, hundreds of movers): treat the whole scene as changed.
    // Otherwise the boxes list every place whose shadows can differ from the previous build (empty: the same instances in another order, nothing really changed).
    bool                          DirtyAll() const { return DirtyAll_; }
    const std::vector<DirtyBox>&  DirtyBoxes() const { return Dirty_; }
    void         Reset();   // releases everything

private:
    struct Geo
    {
        Diligent::RefCntAutoPtr<Diligent::IBottomLevelAS> Blas;
        std::vector<float>    Pos;   // xyz per vertex, only when keepCpu
        std::vector<uint32_t> Idx;   // only when keepCpu
        int                   VertexCount = 0, IndexCount = 0;
        uint32_t              Gen = 0;   // bumped whenever the geometry is replaced (the TLAS must then be rebuilt)
        float                 BMin[3] = {0.f, 0.f, 0.f}, BMax[3] = {0.f, 0.f, 0.f}; // local space bounding box of the vertices
        bool                  HasBounds = false;
    };
    struct WarpSlot   // a BLAS made from the deformed vertices of one pinned instance
    {
        Diligent::RefCntAutoPtr<Diligent::IBottomLevelAS> Blas;
        int      Geometry = -1;
        uint64_t Hash = 0;     // of the pin the BLAS was built with
        bool     Used = false; // claimed this frame
    };

    bool  EnsureScratch(Diligent::Uint64 size);
    bool  BuildBlas(Diligent::RefCntAutoPtr<Diligent::IBottomLevelAS>& blas, const float* xyz, int vertexCount, const uint32_t* idx, int indexCount, bool dynamic, const char* name, bool opaque = true);
    Diligent::IBottomLevelAS* WarpedBlas(const Instance& inst, size_t& slotCursor, uint64_t pinHash);
    bool  EnsureTlas(Diligent::Uint32 instanceCount);
    static uint64_t HashInstance(const Instance& i);
    bool            InstanceBox(const Instance& in, DirtyBox& out) const; // world space box of an instance; false = unknown
    void            ComputeDirty(const std::vector<const Instance*>& live, const std::vector<uint64_t>& hashes, std::vector<DirtyBox>& newBoxes, bool& boxesOk);

    using Uint32 = Diligent::Uint32;
    static constexpr Uint32 kTlasCapacity = 32768; // instances the one TLAS can hold (fixed: the object is never replaced)

    Diligent::RefCntAutoPtr<Diligent::IRenderDevice>  Dev_;
    Diligent::IDeviceContext*                         Ctx_ = nullptr;   // not owned: the renderer's immediate context
    bool                                              Supported_ = false;
    std::string Reason_;

    CutoutPool                                        Cut_;
    std::vector<Geo>                                  Geos_;
    std::vector<WarpSlot>                             Warp_;

    Diligent::RefCntAutoPtr<Diligent::IBuffer>        Scratch_;
    Diligent::Uint64                                  ScratchSize_ = 0;
    Diligent::RefCntAutoPtr<Diligent::IBuffer>        InstanceBuf_;
    Diligent::Uint64                                  InstanceBufSize_ = 0;
    Diligent::RefCntAutoPtr<Diligent::ITopLevelAS>    Tlas_;
    Uint32                                            TlasCapacity_ = 0;
    uint32_t                                          Epoch_ = 1;
    Diligent::RefCntAutoPtr<Diligent::ITopLevelAS>    Placeholder_;
    Diligent::RefCntAutoPtr<Diligent::IBottomLevelAS> DummyBlas_;   // one triangle, for the placeholder TLAS
    uint32_t                                          GenCounter_ = 0;

    std::vector<uint64_t>                             BuiltHashes_;     // per instance of the TLAS as it was built
    std::vector<DirtyBox>                             BuiltBoxes_;      // world box per instance of the TLAS as it was built (parallel to BuiltHashes_; empty when unknown)
    std::vector<DirtyBox>                             Dirty_;           // what changed at the last rebuild (see DirtyBoxes)
    bool                                              DirtyAll_ = true;
    bool                                              BuiltValid_ = false;
    Stats                                             Stats_;
};

} // namespace SparkyRt
