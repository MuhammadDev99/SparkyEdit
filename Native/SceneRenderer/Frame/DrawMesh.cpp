// Frame/DrawMesh.cpp: drawing one mesh / model part. Split out of the former SceneRenderer.cpp; the code is unchanged.
#include "Internal/RendererContext.h"

// Draws one mesh. `camera` = world -> clip. Leaves the mesh pipeline bound.
bool SRRenderer::DrawMesh(const DrawCmd& d, const Mat4& camera)
{
    // Fine CPU timing (ShadowPerf.h, SPARKYEDIT_SHADOW_PERF_DETAIL=0 switches it off): where the recording time of one draw goes. The depth pre pass and the colour pass have a set of six phases each
    // (Consts, SetPso, MaskBind, Commit, Buffers, Draw: consecutive in the enum).
    const int           pb = PrepassNow ? (int)SparkyPerf::PreDmConsts : (int)SparkyPerf::ColDmConsts;
    SparkyPerf::FineLap perf(pb);
    if (!MeshReady || d.Mesh < 0 || !MeshPso || !MeshSrb || !MeshCb)
        return false;
    const bool isModel = d.Mesh >= 2; // 0 / 1: the built-in meshes, 2 + n: imported model part n
    const MeshData* mp = nullptr;
    if (isModel)
    {
        const size_t k = (size_t)(d.Mesh - 2);
        if (!ModelReady || !ModelPso || k >= ModelParts.size() || !ModelParts[k].Used || !ModelParts[k].Srb)
            return false;
        mp = &ModelParts[k];
    }
    else
    {
        mp = &Meshes[d.Mesh];
    }
    const MeshData& m = *mp;
    if (!m.VB || !m.IB || m.IndexCount == 0)
        return false;

    // Reads the shadow mask of the current depth buffer: an opaque draw (the ones the depth pre pass drew), never the pre pass itself and never a see through surface
    const bool pbrTransparent = d.HasPbr && (d.PbrOpacity < 0.999f || d.PbrTex[6] > 0 || d.PbrTex[0] > 0);
    const bool useMask = MaskLive && MaskTex && !PrepassNow && d.Opacity >= 0.999f && !pbrTransparent && !(isModel && m.Blend && ModelBlendPso);

    {
        MapHelper<MeshConsts> cb(Ctx, MeshCb, MAP_WRITE, MAP_FLAG_DISCARD);
        std::memcpy(cb->World, d.Model.m, sizeof(cb->World));
        const Mat4 n = NormalMatrix(d.Model);
        std::memcpy(cb->Normal, n.m, sizeof(cb->Normal));
        std::memcpy(cb->Camera, camera.m, sizeof(cb->Camera));
        cb->Color[0]  = m.Albedo[0];
        cb->Color[1]  = m.Albedo[1];
        cb->Color[2]  = m.Albedo[2];
        cb->Color[3]  = d.Opacity;
        cb->Params[0] = m.Checker;
        cb->Params[1] = m.Edge;
        cb->Params[2] = d.SpecOverride >= 0.f ? d.SpecOverride : m.Specular;
        cb->Params[3] = d.ShininessOverride >= 1.f ? d.ShininessOverride : m.Shininess;
        if (SceneBlockActive)
        {
            cb->Eye[0] = SceneBlockEye[0];
            cb->Eye[1] = SceneBlockEye[1];
            cb->Eye[2] = SceneBlockEye[2];
            cb->Eye[3] = 1.f;
        }
        else if (ViewActive)
        {
            cb->Eye[0] = ViewEye[0];
            cb->Eye[1] = ViewEye[1];
            cb->Eye[2] = ViewEye[2];
            cb->Eye[3] = 1.f; // a free camera is always a perspective one
        }
        else
        {
            cb->Eye[0] = 0.f;
            cb->Eye[1] = 0.f;
            cb->Eye[2] = CameraDistance;
            cb->Eye[3] = CameraDistance > 0.f ? 1.f : 0.f;
        }
        cb->Flags[0] = d.Unlit ? 1.f : 0.f;
        cb->Flags[1] = PrepassNow ? 1.f : 0.f;
        cb->Flags[2] = useMask ? 1.f : 0.f;
        cb->Flags[3] = 0.f;
        for (int k = 0; k < 4; ++k)
            cb->Crop[k] = d.Cropped ? d.Crop[k] : 0.f; // Crop on a 3D object: the GPU clips the geometry at these planes (see CropDistances in the mesh shaders)
        cb->Pbr[0] = d.HasPbr ? 1.f : 0.f;
        cb->Pbr[1] = d.PbrMetallic;
        cb->Pbr[2] = d.PbrRoughness;
        cb->Pbr[3] = d.PbrNormalStr;
        cb->PbrColor[0] = d.PbrBase[0];
        cb->PbrColor[1] = d.PbrBase[1];
        cb->PbrColor[2] = d.PbrBase[2];
        cb->PbrColor[3] = d.PbrUvTiling;
        cb->PbrEmissive[0] = d.PbrEmissive[0];
        cb->PbrEmissive[1] = d.PbrEmissive[1];
        cb->PbrEmissive[2] = d.PbrEmissive[2];
        cb->PbrEmissive[3] = d.PbrAoStr;
        cb->PbrMaps[0] = (d.HasPbr && d.PbrTex[0] > 0) ? 1.f : 0.f;
        cb->PbrMaps[1] = (d.HasPbr && d.PbrTex[1] > 0) ? 1.f : 0.f;
        cb->PbrMaps[2] = (d.HasPbr && d.PbrTex[2] > 0) ? 1.f : 0.f;
        const int maskBits = (d.HasPbr && d.PbrTex[3] > 0 ? 1 : 0) | (d.HasPbr && d.PbrTex[4] > 0 ? 2 : 0) | (d.HasPbr && d.PbrTex[5] > 0 ? 4 : 0) | (d.HasPbr && d.PbrTex[6] > 0 ? 8 : 0);
        cb->PbrMaps[3] = (float)maskBits;
        cb->PbrExtra[0] = d.HasPbr ? d.PbrOpacity : 1.f;
        cb->PbrExtra[1] = cb->PbrExtra[2] = cb->PbrExtra[3] = 0.f;
        cb->WarpOn[0] = d.Warped ? 1.f : 0.f;
        cb->WarpOn[1] = cb->WarpOn[2] = cb->WarpOn[3] = 0.f;
        if (isModel)
        {
            cb->WarpOn[1] = m.Blend && ModelBlendPso ? 2.f : (m.Cutout || m.Blend ? 1.f : 0.f);
            cb->WarpOn[2] = m.Cutoff;
            cb->WarpOn[3] = m.BaseAlpha;
        }
        for (int k = 0; k < 8; ++k)
        {
            cb->Warp[k][0] = d.Warp[k][0];
            cb->Warp[k][1] = d.Warp[k][1];
            cb->Warp[k][2] = d.Warp[k][2];
            cb->Warp[k][3] = 0.f;
        }
        if (isModel)
            cb->Warp[0][3] = (float)std::clamp(d.Filter, 0, 2);
    }

    perf.To(pb + 1); // SetPso: the pipeline choice + SetPipelineState
    const bool useFastMaskPso = useMask && PrepassRan;
    IPipelineState*         meshPso = isModel
        ? (m.Blend && ModelBlendPso ? ModelBlendPso.RawPtr() : (useFastMaskPso && ModelMaskPso ? ModelMaskPso.RawPtr() : ModelPso.RawPtr()))
        : (useFastMaskPso && MeshMaskPso ? MeshMaskPso.RawPtr() : MeshPso.RawPtr());
    IShaderResourceBinding* meshSrb = isModel ? m.Srb.RawPtr() : MeshSrb.RawPtr();
    // The depth pre pass uses its own light pipeline when there is one for this mesh / part (colour writes off, no ray query shader, and with DepthVs its own vertex shader that only
    // computes the clip position; the opaque ones then read the position only vertex buffer)
    bool depthOnly = false;
    bool posStream = false;
    if (PrepassNow && DepthOnlyPrepass)
    {
        IPipelineState*         dPso = nullptr;
        IShaderResourceBinding* dSrb = nullptr;
        bool                    dPos = false; // this pipeline's input layout is the position only stream
        if (!isModel)
        {
            dPso = MeshDepthPso.RawPtr();
            dSrb = MeshDepthSrb.RawPtr();
            dPos = MeshDepthPosStream;
        }
        else if (m.DepthSrb)
        {
            const bool alphaTest = m.Cutout || m.Blend;
            dPso = alphaTest ? ModelDepthCutoutPso.RawPtr() : ModelDepthPso.RawPtr();
            dSrb = m.DepthSrb.RawPtr();
            dPos = !alphaTest && ModelDepthPosStream;
        }
        if (dPso && dSrb && (!dPos || m.PosVB)) // a pipeline reading the position only stream is never used without that buffer
        {
            meshPso   = dPso;
            meshSrb   = dSrb;
            depthOnly = true;
            posStream = dPos;
        }
    }
    Ctx->SetPipelineState(meshPso);
    perf.To(pb + 2); // MaskBind: the g_RtMask variable lookup (a string search in the SRB) + Set
    if (isModel && !depthOnly && m.BaseTexVar)
    {
        ITextureView* baseSrv = m.BaseTexSrv;
        if (d.LiveTexRole == 0 || d.LiveTexRole == 1)
        {
            if ((SceneRoleMask & (1 << d.LiveTexRole)) != 0 && PairRT[d.LiveTexRole])
                baseSrv = PairRT[d.LiveTexRole]->GetDefaultView(TEXTURE_VIEW_SHADER_RESOURCE);
            else if (WhiteTex)
                baseSrv = WhiteTex->GetDefaultView(TEXTURE_VIEW_SHADER_RESOURCE);
        }
        if (baseSrv)
            m.BaseTexVar->Set(baseSrv);
    }
    if (RtShadersOk && !depthOnly)
        if (IShaderResourceVariable* v = meshSrb->GetVariableByName(SHADER_TYPE_PIXEL, "g_RtMask"))
        {
            ITexture* t = useMask ? MaskTex.RawPtr() : MaskDummy.RawPtr();
            if (t)
                v->Set(t->GetDefaultView(TEXTURE_VIEW_SHADER_RESOURCE));
        }
    if (!depthOnly)
    {
        if (IShaderResourceVariable* sv = meshSrb->GetVariableByName(SHADER_TYPE_PIXEL, "g_SunShadowMap"))
        {
            ITextureView* srv = (SmSunLight >= 0 && SunSmSrv) ? SunSmSrv.RawPtr() : SunSmDummySrv.RawPtr();
            if (srv)
                sv->Set(srv);
        }
        static const char* kPbrVarNames[7] = {"g_PbrAlbedo", "g_PbrMetallic", "g_PbrRoughness", "g_PbrNormal", "g_PbrAo", "g_PbrEmissiveTex", "g_PbrOpacityTex"};
        for (int slot = 0; slot < 7; ++slot)
        {
            if (IShaderResourceVariable* pv = meshSrb->GetVariableByName(SHADER_TYPE_PIXEL, kPbrVarNames[slot]))
            {
                ITexture* tex = nullptr;
                const int h = d.HasPbr ? d.PbrTex[slot] : 0;
                if (h > 0 && (size_t)h <= PbrTextures.size() && PbrTextures[(size_t)(h - 1)])
                    tex = PbrTextures[(size_t)(h - 1)].RawPtr();
                else
                    tex = (slot == 3 && FlatNormalTex) ? FlatNormalTex.RawPtr() : WhiteTex.RawPtr();
                if (tex)
                    pv->Set(tex->GetDefaultView(TEXTURE_VIEW_SHADER_RESOURCE));
            }
        }
    }
    perf.To(pb + 3); // Commit
    Ctx->CommitShaderResources(meshSrb, RESOURCE_STATE_TRANSITION_MODE_TRANSITION);
    perf.To(pb + 4); // Buffers

    IBuffer* vbs[]  = {posStream ? m.PosVB.RawPtr() : m.VB.RawPtr()};
    Uint64   offs[] = {0};
    Ctx->SetVertexBuffers(0, 1, vbs, offs, RESOURCE_STATE_TRANSITION_MODE_TRANSITION, SET_VERTEX_BUFFERS_FLAG_RESET);
    Ctx->SetIndexBuffer(m.IB, 0, RESOURCE_STATE_TRANSITION_MODE_TRANSITION);

    perf.To(pb + 5); // Draw
    DrawIndexedAttribs da;
    da.IndexType  = VT_UINT32;
    da.NumIndices = m.IndexCount;
    Ctx->DrawIndexed(da);
    LastDrawTris      = m.IndexCount / 3;
    LastDrawPosStream = posStream;
    return true;
}
