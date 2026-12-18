// Api/Models.cpp: queueing built-in meshes and imported model parts (SR_AddMesh*, SR_Model*). Split out of the former SceneRenderer.cpp; the code is unchanged.
#include "Internal/RendererContext.h"

// Queues a mesh (SR_MESH_CUBE / SR_MESH_SPHERE). world = 16 floats: the object's WORLD matrix (unit cube edge 1 / sphere diameter 1 -> world), WITHOUT any
// perspective: the renderer applies the camera itself (SR_SetCamera). Meshes are drawn in the order they are added, interleaved with the flat layers.
SR_API int SR_AddMesh(SRRenderer* r, int mesh, const float* world, float opacity)
{
    if (!r || !world || !r->MeshReady || mesh < 0 || mesh > 1)
        return 0;
    DrawCmd cmd;
    cmd.Mesh = mesh;
    std::memcpy(cmd.Model.m, world, sizeof(float) * 16);
    cmd.Opacity = std::clamp(opacity, 0.f, 1.f);
    r->Draws.push_back(cmd);
    return 1;
}

// Same, with a CORNER PIN: corners = 24 floats = the 8 corners of the mesh's box (x, y, z each) where they end up, in the mesh's own space (the box is -0.5..0.5).
// Order: front face (z = +0.5) top left, top right, bottom right, bottom left, then the back face (z = -0.5) in the same order. The whole mesh is bent with them.
SR_API int SR_AddMeshWarped(SRRenderer* r, int mesh, const float* world, float opacity, const float* corners)
{
    if (!r || !world || !corners || !r->MeshReady || mesh < 0 || mesh > 1)
        return 0;
    DrawCmd cmd;
    cmd.Mesh = mesh;
    std::memcpy(cmd.Model.m, world, sizeof(float) * 16);
    cmd.Opacity = std::clamp(opacity, 0.f, 1.f);
    cmd.Warped  = true;
    std::memcpy(cmd.Warp, corners, sizeof(float) * 24);
    r->Draws.push_back(cmd);
    return 1;
}

// ---- imported models (glTF parts) ----

SR_API int SR_ModelSupported(SRRenderer* r)
{
    return r && r->ModelReady ? 1 : 0;
}

// Uploads one part of a model. verts = vertexCount * 8 floats (position xyz, normal xyz, uv; uv origin top left = row 0 of the picture), indices = indexCount
// 32 bit indices (a triangle list). rgba = the base colour texture (texW x texH x 4 bytes, straight alpha, row 0 = top) or null. baseColor = 4 floats
// (factor, linear 0..1) or null. cutout 1: pixels whose alpha (texture x base alpha) is below `cutoff` are not drawn. cutout 2: the part is alpha BLENDED
// (texture alpha x base alpha), drawn after the opaque parts, farthest first, without writing depth. Returns the part id (>= 0) or -1.
SR_API int SR_ModelPartCreate(SRRenderer* r, const float* verts, int vertexCount, const uint32_t* indices, int indexCount, const unsigned char* rgba, int texW, int texH,
                              const float* baseColor, int cutout, float cutoff)
{
    if (!r || g_deviceLost || r->DeviceLost || !r->ModelReady || !verts || !indices || vertexCount <= 0 || indexCount < 3 || indexCount % 3 != 0)
        return -1;
    CtxLock ctxLock; // grows r->ModelParts (the frame walks it) and uploads with the shared immediate context

    MeshData m;
    BufferDesc vb;
    vb.Name      = "Sparky model vertices";
    vb.Usage     = USAGE_IMMUTABLE;
    vb.BindFlags = BIND_VERTEX_BUFFER;
    vb.Size      = (Uint64)vertexCount * sizeof(MeshVertex);
    BufferData vd;
    vd.pData    = verts;
    vd.DataSize = vb.Size;
    r->Device->CreateBuffer(vb, &vd, &m.VB);

    BufferDesc ib;
    ib.Name      = "Sparky model indices";
    ib.Usage     = USAGE_IMMUTABLE;
    ib.BindFlags = BIND_INDEX_BUFFER;
    ib.Size      = (Uint64)indexCount * sizeof(Uint32);
    BufferData idxData;
    idxData.pData    = indices;
    idxData.DataSize = ib.Size;
    r->Device->CreateBuffer(ib, &idxData, &m.IB);
    if (!m.VB || !m.IB)
        return -1;
    m.IndexCount = (Uint32)indexCount;
    ComputeMeshBounds(m, verts, vertexCount, 8);

    if (baseColor)
    {
        m.Albedo[0] = std::clamp(baseColor[0], 0.f, 1.f);
        m.Albedo[1] = std::clamp(baseColor[1], 0.f, 1.f);
        m.Albedo[2] = std::clamp(baseColor[2], 0.f, 1.f);
        m.BaseAlpha = std::clamp(baseColor[3], 0.f, 1.f);
    }
    else
    {
        m.Albedo[0] = m.Albedo[1] = m.Albedo[2] = 1.f;
    }
    m.Specular  = 0.12f;
    m.Shininess = 32.f;
    m.Checker   = 0.f;
    m.Edge      = 0.f;
    m.Cutout    = cutout == 1;
    m.Blend     = cutout >= 2;
    m.Cutoff    = std::clamp(cutoff, 0.f, 1.f);

    ITextureView* srv = r->WhiteTex->GetDefaultView(TEXTURE_VIEW_SHADER_RESOURCE);
    if (rgba && texW > 0 && texH > 0)
    {
        TextureDesc td;
        td.Name      = "Sparky model texture";
        td.Type      = RESOURCE_DIM_TEX_2D;
        td.Width     = (Uint32)texW;
        td.Height    = (Uint32)texH;
        td.Format    = TEX_FORMAT_RGBA8_UNORM;
        td.MipLevels = 0; // the full chain, filled by GenerateMips
        td.BindFlags = BIND_SHADER_RESOURCE | BIND_RENDER_TARGET;
        td.MiscFlags = MISC_TEXTURE_FLAG_GENERATE_MIPS;
        td.Usage     = USAGE_DEFAULT;
        r->Device->CreateTexture(td, nullptr, &m.Tex);
        if (m.Tex)
        {
            Box box{0, (Uint32)texW, 0, (Uint32)texH};
            TextureSubResData sub;
            sub.pData  = rgba;
            sub.Stride = (Uint64)texW * 4;
            r->Ctx->UpdateTexture(m.Tex, 0, 0, box, sub, RESOURCE_STATE_TRANSITION_MODE_TRANSITION, RESOURCE_STATE_TRANSITION_MODE_TRANSITION);
            ITextureView* view = m.Tex->GetDefaultView(TEXTURE_VIEW_SHADER_RESOURCE);
            r->Ctx->GenerateMips(view);
            srv = view;
        }
    }

    r->ModelPso->CreateShaderResourceBinding(&m.Srb, true);
    if (!m.Srb)
        return -1;
    if (IShaderResourceVariable* v = m.Srb->GetVariableByName(SHADER_TYPE_VERTEX, "MeshConstants"))
        v->Set(r->MeshCb);
    if (IShaderResourceVariable* v = m.Srb->GetVariableByName(SHADER_TYPE_PIXEL, "MeshConstants"))
        v->Set(r->MeshCb);
    if (IShaderResourceVariable* v = m.Srb->GetVariableByName(SHADER_TYPE_PIXEL, "LightConstants"))
        v->Set(r->LightCb);
    m.BaseTexSrv = srv;
    m.BaseTexVar = m.Srb->GetVariableByName(SHADER_TYPE_PIXEL, "g_BaseTex");
    if (m.BaseTexVar)
        m.BaseTexVar->Set(srv);
    // Positions only (12 bytes per vertex) for the depth only pre pass of an opaque part (RendererContext.h DepthVs). Cut out / blended parts keep reading the normal vertex buffer (they need the uv).
    if (r->DepthOnlyPrepass && r->ModelDepthPosStream && !m.Cutout && !m.Blend)
    {
        std::vector<float> pos((size_t)vertexCount * 3);
        for (int i = 0; i < vertexCount; ++i)
        {
            pos[(size_t)i * 3 + 0] = verts[(size_t)i * 8 + 0];
            pos[(size_t)i * 3 + 1] = verts[(size_t)i * 8 + 1];
            pos[(size_t)i * 3 + 2] = verts[(size_t)i * 8 + 2];
        }
        BufferDesc pb;
        pb.Name      = "Sparky model positions";
        pb.Usage     = USAGE_IMMUTABLE;
        pb.BindFlags = BIND_VERTEX_BUFFER;
        pb.Size      = (Uint64)pos.size() * sizeof(float);
        BufferData pd;
        pd.pData    = pos.data();
        pd.DataSize = pb.Size;
        r->Device->CreateBuffer(pb, &pd, &m.PosVB);
    }

    // The binding for the depth only prepass pipeline of this part (a cut out part reads the texture's alpha, an opaque one only needs the vertex shader's constants)
    if (r->DepthOnlyPrepass)
    {
        const bool      alphaTest = m.Cutout || m.Blend; // a blended part is drawn as a cut out one when there is no blend pipeline
        IPipelineState* dp        = alphaTest ? r->ModelDepthCutoutPso.RawPtr() : r->ModelDepthPso.RawPtr();
        if (dp)
        {
            dp->CreateShaderResourceBinding(&m.DepthSrb, true);
            bool ok = m.DepthSrb != nullptr;
            if (ok && !alphaTest && r->ModelDepthPosStream && !m.PosVB)
                ok = false; // the opaque depth pipeline reads the position only stream and this part has none: it is drawn by the prepass with the full shader
            if (ok)
            {
                if (IShaderResourceVariable* v = m.DepthSrb->GetVariableByName(SHADER_TYPE_VERTEX, "MeshConstants"))
                    v->Set(r->MeshCb);
                else
                    ok = false;
                if (alphaTest && ok)
                {
                    if (IShaderResourceVariable* v = m.DepthSrb->GetVariableByName(SHADER_TYPE_PIXEL, "MeshConstants"))
                        v->Set(r->MeshCb);
                    if (IShaderResourceVariable* v = m.DepthSrb->GetVariableByName(SHADER_TYPE_PIXEL, "g_BaseTex"))
                        v->Set(srv);
                    else
                        ok = false;
                }
            }
            if (!ok)
                m.DepthSrb.Release(); // this part is drawn by the prepass with the full shader
        }
    }
    m.Used = true;

    int id = -1;
    for (size_t i = 0; i < r->ModelParts.size(); ++i)
        if (!r->ModelParts[i].Used)
        {
            r->ModelParts[i] = m;
            id               = (int)i;
            break;
        }
    if (id < 0)
    {
        r->ModelParts.push_back(m);
        id = (int)r->ModelParts.size() - 1;
    }
    if (r->RtShadersOk)
    {
        r->BindTlas(r->ModelParts[(size_t)id].Srb);
        // Every opaque part becomes a BLAS (the TLAS instances it later). A cut out part (leaves, grass, fences) becomes a NON opaque one, with its alpha registered in the
        // cutout pool so the ray query can tell a solid texel from a hole. Blended (glass) parts cast no sun shadow.
        const bool traceNow = r->RtSet.Enabled && r->RtWanted && r->Rt.Supported() && r->RtSet.Strength > 0.001f;
        r->Rt.Cutouts().Clear(id);
        r->Rt.ReleaseGeometry(2 + id);
        if (traceNow)
            RtBuildPartGeometry(r, id, verts, vertexCount, indices, indexCount, rgba, texW, texH);
        else
        {
            // Shadows are off: a BLAS per part (~3 ms each, a 40 part scene object = 120 ms inside the first frame that draws it) would be built for nothing. Keep a copy and build it
            // in RtBuildPendingGeometry, the first frame that traces.
            auto pending = std::make_shared<RtPendingGeo>();
            pending->Verts.assign(verts, verts + (size_t)vertexCount * 8);
            pending->Idx.assign(indices, indices + indexCount);
            if (r->ModelParts[(size_t)id].Cutout && rgba && texW > 0 && texH > 0)
            {
                pending->Rgba.assign(rgba, rgba + (size_t)texW * (size_t)texH * 4);
                pending->TexW = texW;
                pending->TexH = texH;
            }
            r->ModelParts[(size_t)id].RtPending = std::move(pending);
        }
    }
    return id;
}

// Builds the ray tracing geometry of imported part `id` (see SR_ModelPartCreate for the rules). The caller holds the context lock (SR_ModelPartCreate / the frame).
void RtBuildPartGeometry(SRRenderer* r, int id, const float* verts, int vertexCount, const uint32_t* indices, int indexCount, const unsigned char* rgba, int texW, int texH)
{
    if (id < 0 || (size_t)id >= r->ModelParts.size() || !r->ModelParts[(size_t)id].Used)
        return;
    const MeshData& m = r->ModelParts[(size_t)id];
    r->Rt.Cutouts().Clear(id);
    if (m.Cutout)
    {
        if (r->Rt.Cutouts().Set(id, verts, 8, vertexCount, indices, indexCount, rgba, texW, texH, m.BaseAlpha, m.Cutoff))
            r->Rt.SetGeometry(2 + id, verts, 8, vertexCount, indices, indexCount, false, true);
        else
        {
            OutputDebugStringA(("SceneRenderer: cut out part " + std::to_string(id) + " casts no ray traced shadow: " + r->Rt.Cutouts().Problem() + "\n").c_str());
            r->Rt.ReleaseGeometry(2 + id);
        }
    }
    else if (!m.Blend)
        r->Rt.SetGeometry(2 + id, verts, 8, vertexCount, indices, indexCount, false);
    else
        r->Rt.ReleaseGeometry(2 + id);
}

// Every part uploaded while shadows were off gets its ray tracing geometry now (once; the first frame that traces pays for all of them).
void RtBuildPendingGeometry(SRRenderer* r)
{
    for (size_t i = 0; i < r->ModelParts.size(); ++i)
    {
        if (!r->ModelParts[i].Used || !r->ModelParts[i].RtPending)
            continue;
        std::shared_ptr<RtPendingGeo> p = std::move(r->ModelParts[i].RtPending);
        r->ModelParts[i].RtPending.reset();
        RtBuildPartGeometry(r, (int)i, p->Verts.data(), (int)(p->Verts.size() / 8), p->Idx.data(), (int)p->Idx.size(), p->Rgba.empty() ? nullptr : p->Rgba.data(), p->TexW, p->TexH);
    }
}

// Replaces the vertices of an uploaded part (same vertex count, same layout as SR_ModelPartCreate: vertexCount * 8 floats). For POSED models: the host skins the mesh on the CPU and calls this once per
// part and frame; every posed instance of a model has parts of its own, because the vertex buffer holds one pose. The first call turns the immutable vertex buffers into default usage ones;
// pass the triangle list (indices) with that first call (null afterwards) so the ray traced shadow geometry can follow the pose. Opaque parts only: a cut out part keeps its shadow of the rest pose.
// Returns 1 when the vertices were replaced, 0 on failure (the part keeps what it had).
SR_API int SR_ModelPartUpdate(SRRenderer* r, int part, const float* verts, int vertexCount, const uint32_t* indices, int indexCount)
{
    if (!r || g_deviceLost || r->DeviceLost || !r->ModelReady || !verts || vertexCount <= 0)
        return 0;
    CtxLock ctxLock;
    if (part < 0 || part >= (int)r->ModelParts.size())
        return 0;
    MeshData& m = r->ModelParts[(size_t)part];
    if (!m.Used || !m.VB)
        return 0;
    const Uint64 vbSize = (Uint64)vertexCount * sizeof(MeshVertex);
    if (m.VB->GetDesc().Size != vbSize)
        return 0; // the vertex count of a part never changes

    std::vector<float> pos;
    if (m.PosVB)
    {
        pos.resize((size_t)vertexCount * 3);
        for (int i = 0; i < vertexCount; ++i)
        {
            pos[(size_t)i * 3 + 0] = verts[(size_t)i * 8 + 0];
            pos[(size_t)i * 3 + 1] = verts[(size_t)i * 8 + 1];
            pos[(size_t)i * 3 + 2] = verts[(size_t)i * 8 + 2];
        }
    }

    if (!m.Dynamic)
    {
        BufferDesc vb;
        vb.Name      = "Sparky posed model vertices";
        vb.Usage     = USAGE_DEFAULT;
        vb.BindFlags = BIND_VERTEX_BUFFER;
        vb.Size      = vbSize;
        BufferData vd;
        vd.pData    = verts;
        vd.DataSize = vbSize;
        RefCntAutoPtr<IBuffer> freshVb;
        r->Device->CreateBuffer(vb, &vd, &freshVb);
        if (!freshVb)
            return 0;

        RefCntAutoPtr<IBuffer> freshPos;
        if (m.PosVB)
        {
            BufferDesc pb;
            pb.Name      = "Sparky posed model positions";
            pb.Usage     = USAGE_DEFAULT;
            pb.BindFlags = BIND_VERTEX_BUFFER;
            pb.Size      = (Uint64)pos.size() * sizeof(float);
            BufferData pd;
            pd.pData    = pos.data();
            pd.DataSize = pb.Size;
            r->Device->CreateBuffer(pb, &pd, &freshPos);
            if (!freshPos)
                return 0;
        }
        m.VB = freshVb;
        if (m.PosVB)
            m.PosVB = freshPos;
        m.Dynamic = true;
        if (indices && indexCount >= 3)
            m.DynIdx = std::make_shared<std::vector<uint32_t>>(indices, indices + indexCount);
    }
    else
    {
        r->Ctx->UpdateBuffer(m.VB, 0, vbSize, verts, RESOURCE_STATE_TRANSITION_MODE_TRANSITION);
        if (m.PosVB && !pos.empty())
            r->Ctx->UpdateBuffer(m.PosVB, 0, (Uint64)pos.size() * sizeof(float), pos.data(), RESOURCE_STATE_TRANSITION_MODE_TRANSITION);
    }

    ComputeMeshBounds(m, verts, vertexCount, 8); // the culling box follows the pose

    if (r->RtShadersOk && !m.Cutout && !m.Blend)
    {
        const bool traceNow = r->RtSet.Enabled && r->RtWanted && r->Rt.Supported() && r->RtSet.Strength > 0.001f;
        if (m.RtPending)
        {
            m.RtPending->Verts.assign(verts, verts + (size_t)vertexCount * 8); // shadows are off: the geometry is built later, from the posed vertices
        }
        else if (traceNow && m.DynIdx && !m.DynIdx->empty())
        {
            RtBuildPartGeometry(r, part, verts, vertexCount, m.DynIdx->data(), (int)m.DynIdx->size(), nullptr, 0, 0);
        }
    }
    return 1;
}

SR_API void SR_ModelPartRelease(SRRenderer* r, int part)
{
    CtxLock ctxLock;
    if (!r || part < 0 || part >= (int)r->ModelParts.size())
        return;
    r->ModelParts[(size_t)part] = MeshData{};
    r->Rt.ReleaseGeometry(2 + part);
    r->Rt.Cutouts().Clear(part);
}

// Queues a model part. world = 16 floats like SR_AddMesh (the model is stored centred, fitted to a sphere of diameter 1: the same world matrix as a built-in
// sphere places it). corners = 24 floats of a corner pin (see SR_AddMeshWarped) or null.
SR_API int SR_AddModelPartEx(SRRenderer* r, int part, const float* world, float opacity, const float* corners, int filter)
{
    if (!r || !world || !r->ModelReady || part < 0 || part >= (int)r->ModelParts.size() || !r->ModelParts[(size_t)part].Used)
        return 0;
    DrawCmd cmd;
    cmd.Mesh   = 2 + part;
    cmd.Filter = std::clamp(filter, 0, 2);
    std::memcpy(cmd.Model.m, world, sizeof(float) * 16);
    cmd.Opacity = std::clamp(opacity, 0.f, 1.f);
    if (corners)
    {
        cmd.Warped = true;
        std::memcpy(cmd.Warp, corners, sizeof(float) * 24);
    }
    r->Draws.push_back(cmd);
    return 1;
}

// Marks the draw queued last (SR_AddMesh / SR_AddMeshWarped / SR_AddModelPart(Ex)) as UNLIT: no light interaction (its colour or texture is drawn as it is, ambient and
// lights ignored, no shading, no specular) and it does not cast shadows. For skyboxes and backdrops. Call it right after queueing the draw; no effect on flat layers.
SR_API void SR_SetLastDrawUnlit(SRRenderer* r, int unlit)
{
    if (!r || r->Draws.empty() || r->Draws.back().Mesh < 0)
        return;
    r->Draws.back().Unlit = unlit != 0;
}

// Marks the draw queued last (SR_AddMesh / SR_AddMeshWarped / SR_AddModelPart(Ex)) as CUT in 3D: the part of the object's box given by left / top / right / bottom (fractions 0..1 of the box's width / height,
// in the mesh's own space with +Y up) is clipped away by the GPU, so it has no pixels and writes no depth. Call it right after queueing the draw, for every part of the object. No effect on flat layers.
SR_API void SR_SetLastDrawCrop(SRRenderer* r, float left, float top, float right, float bottom)
{
    if (!r || r->Draws.empty() || r->Draws.back().Mesh < 0)
        return;
    DrawCmd& d = r->Draws.back();
    const float v[4] = {left, top, right, bottom};
    for (int k = 0; k < 4; ++k)
        d.Crop[k] = std::isfinite(v[k]) ? std::clamp(v[k], 0.f, 1.f) : 0.f;
    d.Cropped = d.Crop[0] > 0.f || d.Crop[1] > 0.f || d.Crop[2] > 0.f || d.Crop[3] > 0.f;
}

SR_API int SR_CreatePbrTexture(SRRenderer* r, int width, int height, const void* rgbaBytes, int srgb)
{
    if (!r || !r->Device || !rgbaBytes || width <= 0 || height <= 0)
        return 0;
    TextureDesc td;
    td.Name      = "Sparky PBR texture";
    td.Type      = RESOURCE_DIM_TEX_2D;
    td.Width     = (Uint32)width;
    td.Height    = (Uint32)height;
    td.Format    = srgb ? TEX_FORMAT_RGBA8_UNORM_SRGB : TEX_FORMAT_RGBA8_UNORM;
    td.BindFlags = BIND_SHADER_RESOURCE;
    td.Usage     = USAGE_IMMUTABLE;
    TextureSubResData sub;
    sub.pData  = rgbaBytes;
    sub.Stride = (Uint64)width * 4;
    TextureData data;
    data.pSubResources   = &sub;
    data.NumSubresources = 1;
    RefCntAutoPtr<ITexture> tex;
    r->Device->CreateTexture(td, &data, &tex);
    if (!tex)
        return 0;
    for (size_t i = 0; i < r->PbrTextures.size(); ++i)
    {
        if (!r->PbrTextures[i])
        {
            r->PbrTextures[i] = tex;
            return (int)(i + 1);
        }
    }
    r->PbrTextures.push_back(tex);
    return (int)r->PbrTextures.size();
}

SR_API void SR_DestroyPbrTexture(SRRenderer* r, int texHandle)
{
    if (!r || texHandle <= 0 || (size_t)texHandle > r->PbrTextures.size())
        return;
    r->PbrTextures[(size_t)(texHandle - 1)].Release();
}

SR_API void SR_SetLastDrawPbr(SRRenderer* r, float baseR, float baseG, float baseB, float metallic, float roughness, float normalStrength, float aoStrength, float emissiveR, float emissiveG, float emissiveB, float uvTiling, int albedoTex, int metallicTex, int roughnessTex, int normalTex, int aoTex, int emissiveTex, float opacity, int opacityTex)
{
    if (!r || r->Draws.empty() || r->Draws.back().Mesh < 0)
        return;
    DrawCmd& d = r->Draws.back();
    d.HasPbr       = true;
    d.PbrBase[0]   = std::isfinite(baseR) ? std::clamp(baseR, 0.f, 1.f) : 1.f;
    d.PbrBase[1]   = std::isfinite(baseG) ? std::clamp(baseG, 0.f, 1.f) : 1.f;
    d.PbrBase[2]   = std::isfinite(baseB) ? std::clamp(baseB, 0.f, 1.f) : 1.f;
    d.PbrMetallic  = std::isfinite(metallic) ? std::clamp(metallic, 0.f, 1.f) : 0.f;
    d.PbrRoughness = std::isfinite(roughness) ? std::clamp(roughness, 0.04f, 1.f) : 0.5f;
    d.PbrNormalStr = std::isfinite(normalStrength) ? std::clamp(normalStrength, 0.f, 2.f) : 1.f;
    d.PbrAoStr     = std::isfinite(aoStrength) ? std::clamp(aoStrength, 0.f, 1.f) : 1.f;
    d.PbrEmissive[0] = std::isfinite(emissiveR) ? std::max(0.f, emissiveR) : 0.f;
    d.PbrEmissive[1] = std::isfinite(emissiveG) ? std::max(0.f, emissiveG) : 0.f;
    d.PbrEmissive[2] = std::isfinite(emissiveB) ? std::max(0.f, emissiveB) : 0.f;
    d.PbrUvTiling  = std::isfinite(uvTiling) ? std::clamp(uvTiling, 0.05f, 100.f) : 1.f;
    d.PbrOpacity   = std::isfinite(opacity) ? std::clamp(opacity, 0.f, 1.f) : 1.f;
    d.PbrTex[0]    = albedoTex;
    d.PbrTex[1]    = metallicTex;
    d.PbrTex[2]    = roughnessTex;
    d.PbrTex[3]    = normalTex;
    d.PbrTex[4]    = aoTex;
    d.PbrTex[5]    = emissiveTex;
    d.PbrTex[6]    = opacityTex;
}

// Same as SR_AddModelPartEx with smooth texture filtering (kept so a host built before the filter option still links).
SR_API int SR_AddModelPart(SRRenderer* r, int part, const float* world, float opacity, const float* corners)
{
    return SR_AddModelPartEx(r, part, world, opacity, corners, 0);
}

// Stage 11: binds the captured GPU role texture (0 = From, 1 = To) to g_BaseTex of the last queued model part draw (zero CPU readback).
// specular / shininess >= 0 override the mesh's default specular response for crisp studio sheen.
SR_API void SR_SetLastDrawLiveTex(SRRenderer* r, int role, float specular, float shininess)
{
    if (!r || r->Draws.empty() || r->Draws.back().Mesh < 2)
        return;
    DrawCmd& d = r->Draws.back();
    d.LiveTexRole = (role == 0 || role == 1) ? role : -1;
    if (specular >= 0.f && std::isfinite(specular))
        d.SpecOverride = std::clamp(specular, 0.f, 2.f);
    if (shininess >= 1.f && std::isfinite(shininess))
        d.ShininessOverride = std::clamp(shininess, 1.f, 256.f);
}

// Stage 11: begins a 3D scene transition block with its own perspective camera (viewProj16 row-major, eye3 world pos) and optional studio lighting rig.
SR_API int SR_BeginSceneBlock(SRRenderer* r, const float* viewProj16, const float* eye3, int overrideLights, const float* ambientRgb, const SRLight* lights, int lightCount)
{
    if (!r || !viewProj16 || !r->ModelReady)
        return 0;
    DrawCmd cmd;
    cmd.IsSceneBegin = true;
    std::memcpy(cmd.SceneCamera.m, viewProj16, sizeof(float) * 16);
    if (eye3)
    {
        cmd.SceneEye[0] = eye3[0];
        cmd.SceneEye[1] = eye3[1];
        cmd.SceneEye[2] = eye3[2];
    }
    cmd.SceneEye[3] = 1.f;
    if (overrideLights)
    {
        SceneBlockLights sl;
        if (ambientRgb)
        {
            sl.Ambient[0] = ambientRgb[0];
            sl.Ambient[1] = ambientRgb[1];
            sl.Ambient[2] = ambientRgb[2];
        }
        if (lights && lightCount > 0)
        {
            const int n = std::min(lightCount, kMaxLights);
            sl.Lights.assign(lights, lights + n);
        }
        cmd.SceneLightsIndex = (int)r->FrameSceneLights.size();
        r->FrameSceneLights.push_back(std::move(sl));
    }
    r->Draws.push_back(cmd);
    return 1;
}

// Stage 11: ends a 3D scene transition block and restores the main canvas camera & lights.
SR_API int SR_EndSceneBlock(SRRenderer* r)
{
    if (!r)
        return 0;
    DrawCmd cmd;
    cmd.IsSceneEnd = true;
    r->Draws.push_back(cmd);
    return 1;
}
