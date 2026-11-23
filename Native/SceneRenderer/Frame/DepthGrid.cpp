// Frame/DepthGrid.cpp: the DEPTH MESH of the 3D scene (Stage 10 of the VFX unlock plan, docs/vfx-unlock/stage-10-depth-mesh.md).
//
// A video / image clip of the 3D scene is a flat quad. With the Transform's Depth Mesh switch the host hands the renderer a z per vertex of a (Cols + 1) x (Rows + 1) grid (SR_SetLastDrawDepthGrid) and this
// file draws the SAME picture on that grid: PsoDepthGrid = the layer pixel shader + the grid vertex shader (kVSDepthGrid) + one vertex stream with the z of every vertex.
//   * The picture, its effects (they run on the flat picture BEFORE: PlanInput::DepthGrid ends the plan with a present pass), opacity and MSAA are the layer's own.
//   * The grid writes real depth (like PsoDepth): the camera, the meshes, depth of field (it reads the canvas depth buffer) and the 3D draw order see it.
//   * The shared resource layout does not change: a vertex buffer is not a shader resource.
// The z values come from the C# side (DepthMeshBuilder / DepthMeshSource), which also cuts the triangles that stretch over a depth jump and passes the survivors as an index list.
#include "Internal/RendererContext.h"
#include "Shaders/DepthMeshUse.h"

bool SRRenderer::GridWanted(const DrawCmd& d) const
{
    if (d.GridIndex < 0 || (size_t)d.GridIndex >= FrameGrids.size())
        return false;
    if (!PsoDepthGrid || !(d.Depth || ViewActive) || !PsoDepth)
        return false;
    if (d.IsText || d.Mesh >= 0 || d.IsAdjust || d.IsIsoBegin || d.IsIsoEnd || d.IsParticles || d.EmitIndex >= 0)
        return false;
    if (d.TransEffect > 0 || d.PairRole >= 0)
        return false; // transitions are flat only
    return true;
}

namespace
{
    // A dynamic buffer that only grows; its contents are rewritten for every draw (MAP_FLAG_DISCARD).
    bool EnsureDynamic(IRenderDevice* device, RefCntAutoPtr<IBuffer>& buf, Uint64& bytes, Uint64 need, Diligent::BIND_FLAGS bind, const char* name)
    {
        if (buf && bytes >= need)
            return true;
        const Uint64 grown = std::max<Uint64>(need, bytes + bytes / 2);
        BufferDesc   bd;
        bd.Name           = name;
        bd.Usage          = USAGE_DYNAMIC;
        bd.BindFlags      = bind;
        bd.CPUAccessFlags = CPU_ACCESS_WRITE;
        bd.Size           = grown;
        RefCntAutoPtr<IBuffer> nb;
        device->CreateBuffer(bd, nullptr, &nb);
        if (!nb)
            return false;
        buf   = nb;
        bytes = grown;
        return true;
    }
}

bool SRRenderer::DrawDepthGrid(const DrawCmd& d)
{
    if (!GridWanted(d))
        return false;
    const SRDepthGrid& g = FrameGrids[(size_t)d.GridIndex];
    if (g.Cols < 1 || g.Rows < 1 || g.Cols > kDepthGridMaxCells || g.Rows > kDepthGridMaxCells)
        return false;
    const Uint64 vertexCount = (Uint64)(g.Cols + 1) * (Uint64)(g.Rows + 1);
    if (g.Z.size() != (size_t)vertexCount)
        return false;

    // ---- the z stream
    if (!EnsureDynamic(Device, GridVb, GridVbBytes, vertexCount * sizeof(float), BIND_VERTEX_BUFFER, "Sparky depth grid z"))
        return false;
    {
        MapHelper<float> m(Ctx, GridVb, MAP_WRITE, MAP_FLAG_DISCARD);
        if (!m)
            return false;
        std::memcpy((float*)m, g.Z.data(), (size_t)vertexCount * sizeof(float));
    }

    // ---- the triangles: the cut list of the host, or every cell as two triangles (kept per grid size)
    IBuffer* ib     = nullptr;
    Uint32   icount = 0;
    if (!g.Idx.empty())
    {
        if (g.Idx.size() % 3 != 0)
            return false;
        if (!EnsureDynamic(Device, GridIb, GridIbBytes, (Uint64)g.Idx.size() * sizeof(uint32_t), BIND_INDEX_BUFFER, "Sparky depth grid indices"))
            return false;
        {
            MapHelper<uint32_t> m(Ctx, GridIb, MAP_WRITE, MAP_FLAG_DISCARD);
            if (!m)
                return false;
            std::memcpy((uint32_t*)m, g.Idx.data(), g.Idx.size() * sizeof(uint32_t));
        }
        ib     = GridIb;
        icount = (Uint32)g.Idx.size();
        ++GridCutDraws;
    }
    else
    {
        if (!GridStaticIb || GridStaticCols != g.Cols || GridStaticRows != g.Rows)
        {
            std::vector<uint32_t> idx;
            idx.reserve((size_t)g.Cols * (size_t)g.Rows * 6);
            const uint32_t stride = (uint32_t)g.Cols + 1u;
            for (int y = 0; y < g.Rows; ++y)
            {
                for (int x = 0; x < g.Cols; ++x)
                {
                    const uint32_t a = (uint32_t)y * stride + (uint32_t)x, b = a + 1u, c = a + stride, e = c + 1u;
                    if (((x + y) & 1) == 0) // the diagonal flips every other cell: no faint zig zag
                    {
                        idx.push_back(a); idx.push_back(b); idx.push_back(e);
                        idx.push_back(a); idx.push_back(e); idx.push_back(c);
                    }
                    else
                    {
                        idx.push_back(a); idx.push_back(b); idx.push_back(c);
                        idx.push_back(b); idx.push_back(e); idx.push_back(c);
                    }
                }
            }
            BufferDesc bd;
            bd.Name      = "Sparky depth grid indices (full)";
            bd.Usage     = USAGE_IMMUTABLE;
            bd.BindFlags = BIND_INDEX_BUFFER;
            bd.Size      = (Uint64)idx.size() * sizeof(uint32_t);
            BufferData data;
            data.pData    = idx.data();
            data.DataSize = bd.Size;
            RefCntAutoPtr<IBuffer> nb;
            Device->CreateBuffer(bd, &data, &nb);
            if (!nb)
                return false;
            GridStaticIb   = nb;
            GridStaticCols = g.Cols;
            GridStaticRows = g.Rows;
        }
        ib     = GridStaticIb;
        icount = (Uint32)g.Cols * (Uint32)g.Rows * 6u;
    }
    if (icount == 0)
        return true; // every triangle was cut away: nothing to draw

    IBuffer* vbs[]  = {GridVb};
    Uint64   offs[] = {0};
    Ctx->SetVertexBuffers(0, 1, vbs, offs, RESOURCE_STATE_TRANSITION_MODE_TRANSITION, SET_VERTEX_BUFFERS_FLAG_RESET);
    Ctx->SetIndexBuffer(ib, 0, RESOURCE_STATE_TRANSITION_MODE_TRANSITION);
    DrawIndexedAttribs da;
    da.IndexType  = VT_UINT32;
    da.NumIndices = icount;
    Ctx->DrawIndexed(da);
    ++GridDraws;
    GridTriangles += icount / 3u;
    return true;
}
