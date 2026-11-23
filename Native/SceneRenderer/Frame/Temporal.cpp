// Frame/Temporal.cpp: Stage 08 of the VFX unlock plan, TEMPORAL ACCESS for effects (marker `sparky:time(min, max)`, FetchAt in Shaders/LayerShaders.h kPSTimeDecl).
//
// An effect reads the clip's SOURCE picture at other frames. There are no feedback buffers (they would depend on playback history and break scrubbing and export): the frames are the clip's own decoded
// pictures, decoded by the host (C#, LayerDecoder) at the source time of the current frame plus offset * the clip's step per frame, each through a decoder stream of its own, so a frame reached by playing,
// by a seek or by the exporter is the same picture.
//
//   * SR_SetLastDrawTemporal (Api/Layers.cpp) hands the draw `count` pictures (first = offset minOffset), borrowed from the AuxExt cache like the depth / matte pictures.
//   * PrepareTemporal (once per canvas render, after WaitProducers) copies the pictures of every temporal draw into ONE Texture2DArray (slice k = offset TmpMin + k) with GPU copies: no CPU read back and no
//     decoder surface is kept beyond the frame (the pictures go back to the decoder through the usual consumer fence, Api/D3D12Api.cpp: TmpCross). The array is bound as g_AuxTime to every pass of the layer
//     (BindDrawAux); arrays are pooled by size / format / slice count and freed after ~300 unused runs.
//   * VRAM CAP: one layer's array may take SPARKYEDIT_FX_TEMPORAL_CAP_MB (default 128). The host trims the window to the cap before it decodes (LayerDecoder); a window that still passes it here is refused
//     (`temporal=none why=over the cap`). NOT DONE: NV12 storage and half resolution storage (the decoder hands over RGB textures and a copy cannot scale): see docs/vfx-unlock/reports/stage-08.md.
//   * The result of such a draw depends on pictures the static result cache key does not name: it is never kept (Frame/PassExecutor.cpp says why).
//   * PERSISTENT RING (SR_SetLastDrawTemporalRing): the pictures the host hands over are also kept as our own GPU copies (TmpRing, by clip + key). The next frame the host asks SR_TemporalRingHas and decodes only
//     the pictures the ring lacks (playing forward: ONE a frame instead of the whole window, which is what kept NVDEC at 90% with a 12 frame window). Entries unused for ~90 renders, and entries beyond the window + 6 of a clip, are freed.
// Report line (FxDiagBuild, next to the M line of the draw): "T draw=<i> temporal=<full|none> window=<min>..<max> size=<W>x<H> mb=<n> copies=<n> why=<reason>".
#include <algorithm>
#include <cstdio>

#include "Internal/RendererContext.h"
#include "Shaders/SparkyStdUse.h"

void SRRenderer::PrepareTemporal()
{
    ++TmpRun;

    // ring entries nobody asked for during the last ~90 renders (an effect that was removed, a clip that was left) go first
    {
        std::lock_guard<std::mutex> lock(TmpRingMutex);
        for (size_t i = 0; i < TmpRing.size();)
        {
            if (TmpRing[i].LastRun + 90 < TmpRun)
                TmpRing.erase(TmpRing.begin() + (ptrdiff_t)i);
            else
                ++i;
        }
    }

    for (size_t di = 0; di < Draws.size(); ++di)
    {
        DrawCmd& d = Draws[di];
        d.TmpArr = nullptr;
        d.TmpNote.clear();
        if (d.TmpCount <= 0)
            continue;

        auto none = [&](const char* why) {
            char line[220];
            std::snprintf(line, sizeof(line), "T draw=%d temporal=none window=%d..%d size=0x0 mb=0 copies=0 why=%s\n", (int)di, d.TmpMin, d.TmpMin + d.TmpCount - 1, why);
            d.TmpNote  = line;
            d.TmpCount = 0; // every pass sees "no frames": FetchAt returns the effect's input
        };

        if (!Device || !Ctx || !SparkyTemporalEnabled())
        {
            none("no device / SPARKYEDIT_FX_TEMPORAL=off");
            continue;
        }

        auto copyTex = [&](ITexture* from, ITexture* to, Uint32 dstSlice) {
            CopyTextureAttribs ca;
            ca.pSrcTexture              = from;
            ca.SrcMipLevel              = 0;
            ca.SrcSlice                 = 0;
            ca.pDstTexture              = to;
            ca.DstMipLevel              = 0;
            ca.DstSlice                 = dstSlice;
            ca.SrcTextureTransitionMode = RESOURCE_STATE_TRANSITION_MODE_TRANSITION;
            ca.DstTextureTransitionMode = RESOURCE_STATE_TRANSITION_MODE_TRANSITION;
            Ctx->CopyTexture(ca);
        };

        // the picture of every slot: a picture the host handed over, or (ring) one kept by an earlier frame
        ITexture* src[DrawCmd::kMaxTmp] = {};
        int       fresh = 0, reused = 0;
        if (!d.TmpRing)
        {
            for (int k = 0; k < d.TmpCount; ++k)
                src[k] = d.TmpTex[k];
        }
        else
        {
            std::lock_guard<std::mutex> lock(TmpRingMutex);
            bool miss = false;
            for (int k = 0; k < d.TmpCount && !miss; ++k)
            {
                TmpRingEntry* e = nullptr;
                for (TmpRingEntry& c : TmpRing)
                {
                    if (c.Clip == d.TmpClip && c.Key == d.TmpKey[k])
                    {
                        e = &c;
                        break;
                    }
                }
                ITexture* pic = d.TmpTex[k];
                if (!pic)
                {
                    if (!e || !e->Tex)
                    {
                        miss = true;
                        break;
                    }
                    e->LastRun = TmpRun;
                    src[k]     = e->Tex;
                    ++reused;
                    continue;
                }
                const TextureDesc& pd = pic->GetDesc();
                if (pd.Type != RESOURCE_DIM_TEX_2D || pd.SampleCount != 1)
                {
                    src[k] = pic; // the size / format check below refuses it
                    continue;
                }
                if (e && e->Tex && e->W == pd.Width && e->H == pd.Height && e->Fmt == pd.Format)
                {
                    e->LastRun = TmpRun; // the ring has this picture already (a paused frame): use the decoder's, no copy into the ring
                    src[k]     = pic;
                    continue;
                }
                if (!e)
                {
                    TmpRing.emplace_back();
                    e       = &TmpRing.back();
                    e->Clip = d.TmpClip;
                    e->Key  = d.TmpKey[k];
                }
                TextureDesc td;
                td.Name      = "Sparky effect time ring";
                td.Type      = RESOURCE_DIM_TEX_2D;
                td.Width     = pd.Width;
                td.Height    = pd.Height;
                td.MipLevels = 1;
                td.Format    = pd.Format;
                td.BindFlags = BIND_SHADER_RESOURCE;
                td.Usage     = USAGE_DEFAULT;
                e->Tex.Release();
                Device->CreateTexture(td, nullptr, &e->Tex);
                if (!e->Tex)
                {
                    src[k] = pic; // no ring slot: this picture still goes into the window
                    continue;
                }
                e->W       = pd.Width;
                e->H       = pd.Height;
                e->Fmt     = pd.Format;
                e->LastRun = TmpRun;
                copyTex(pic, e->Tex, 0); // keep the picture for the next frames
                src[k] = e->Tex;
                ++fresh;
            }
            // a clip keeps its window + 6 pictures at most; the oldest that no slot of this run uses go first (entries in use have LastRun >= TmpRun)
            const int keepN = d.TmpCount + 6;
            for (;;)
            {
                int    n      = 0;
                size_t oldest = TmpRing.size();
                for (size_t i = 0; i < TmpRing.size(); ++i)
                {
                    if (TmpRing[i].Clip != d.TmpClip)
                        continue;
                    ++n;
                    if (TmpRing[i].LastRun < TmpRun && (oldest == TmpRing.size() || TmpRing[i].LastRun < TmpRing[oldest].LastRun))
                        oldest = i;
                }
                if (n <= keepN || oldest == TmpRing.size())
                    break;
                TmpRing.erase(TmpRing.begin() + (ptrdiff_t)oldest);
            }
            if (miss)
            {
                none("ring miss (the picture was freed or never stored: the effect shows the plain picture for this frame)");
                continue;
            }
        }

        ITexture* first = src[0];
        if (!first)
        {
            none("no pictures");
            continue;
        }
        const TextureDesc& fd   = first->GetDesc();
        bool               same = true; // every picture of one window has the same size and format (one clip, one decoder path)
        for (int k = 1; k < d.TmpCount; ++k)
        {
            const TextureDesc* kd = src[k] ? &src[k]->GetDesc() : nullptr;
            same = same && kd && kd->Width == fd.Width && kd->Height == fd.Height && kd->Format == fd.Format && kd->SampleCount == 1 && kd->Type == RESOURCE_DIM_TEX_2D;
        }
        if (!same || fd.Type != RESOURCE_DIM_TEX_2D)
        {
            none("the pictures of the window differ in size or format (proxy / original mix)");
            continue;
        }
        const uint64_t bpp   = (fd.Format == TEX_FORMAT_RGBA16_FLOAT) ? 8ull : 4ull;
        const uint64_t bytes = (uint64_t)fd.Width * (uint64_t)fd.Height * bpp * (uint64_t)d.TmpCount;
        if (bytes > SparkyTemporalCapBytes())
        {
            none("over the VRAM cap (SPARKYEDIT_FX_TEMPORAL_CAP_MB)");
            continue;
        }

        // an array of this size that no draw of this run has taken yet
        TmpArray* use = nullptr;
        for (TmpArray& a : TmpArrays)
        {
            if (a.Tex && a.LastRun != TmpRun && a.W == (int)fd.Width && a.H == (int)fd.Height && a.N == d.TmpCount && a.Fmt == fd.Format)
            {
                use = &a;
                break;
            }
        }
        if (!use)
        {
            // arrays that no draw has used for a long while go first (a window that changed size or length)
            for (size_t i = 0; i < TmpArrays.size();)
            {
                if (TmpArrays[i].LastRun + 300 < TmpRun)
                    TmpArrays.erase(TmpArrays.begin() + (ptrdiff_t)i);
                else
                    ++i;
            }
            TextureDesc td;
            td.Name      = "Sparky effect time window";
            td.Type      = RESOURCE_DIM_TEX_2D_ARRAY;
            td.Width     = fd.Width;
            td.Height    = fd.Height;
            td.ArraySize = (Uint32)d.TmpCount;
            td.MipLevels = 1;
            td.Format    = fd.Format;
            td.BindFlags = BIND_SHADER_RESOURCE;
            td.Usage     = USAGE_DEFAULT;
            RefCntAutoPtr<ITexture> tex;
            Device->CreateTexture(td, nullptr, &tex);
            if (!tex || !tex->GetDefaultView(TEXTURE_VIEW_SHADER_RESOURCE))
            {
                none("the texture array could not be made (the decoder's format cannot be a shader array)");
                continue;
            }
            TmpArray a;
            a.Tex = tex;
            a.W   = (int)fd.Width;
            a.H   = (int)fd.Height;
            a.N   = d.TmpCount;
            a.Fmt = fd.Format;
            TmpArrays.push_back(std::move(a));
            use = &TmpArrays.back();
        }
        use->LastRun = TmpRun;

        for (int k = 0; k < d.TmpCount; ++k)
            copyTex(src[k], use->Tex, (Uint32)k);
        d.TmpArr = use->Tex.RawPtr();
        char line[220];
        std::snprintf(line, sizeof(line), "T draw=%d temporal=full window=%d..%d size=%ux%u mb=%.1f copies=%d ring=%s decoded=%d reused=%d why=\n", (int)di, d.TmpMin, d.TmpMin + d.TmpCount - 1, (unsigned)fd.Width, (unsigned)fd.Height,
                      (double)bytes / (1024.0 * 1024.0), d.TmpCount, d.TmpRing ? "on" : "off", d.TmpRing ? fresh : d.TmpCount, reused);
        d.TmpNote = line;
    }
}
