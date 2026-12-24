// NvdecDirect.cpp - see NvdecDirect.h. Ported from the scrub POC (devout/scrub/poc/scrub_poc_nvdec.cpp), written against the cuvid API through the MIT licensed
// ffnvcodec dynlink headers (Native/ThirdParties/nv-codec-headers) instead of NVIDIA's sample classes.
#include "NvdecDirect.h"

#include <ffnvcodec/dynlink_loader.h>

extern "C" {
#include <libavcodec/avcodec.h>
#include <libavformat/avformat.h>
#include <libavutil/rational.h>
}

#include <fcntl.h>
#include <sys/mman.h>
#include <sys/stat.h>
#include <unistd.h>

#include <algorithm>
#include <chrono>
#include <cmath>
#include <cstdio>
#include <cstring>
#include <mutex>
#include <unordered_map>
#include <vector>

namespace vdnv
{

namespace
{

CudaFunctions*  g_cu = nullptr;
CuvidFunctions* g_cv = nullptr;

bool LoadApis(std::string& err)
{
    static std::once_flag once;
    static bool           ok = false;
    static std::string    e;
    std::call_once(once, [] {
        if (cuda_load_functions(&g_cu, nullptr) < 0 || !g_cu)
        {
            e = "libcuda.so.1 could not be loaded";
            return;
        }
        if (cuvid_load_functions(&g_cv, nullptr) < 0 || !g_cv)
        {
            e = "libnvcuvid.so.1 could not be loaded";
            return;
        }
        ok = true;
    });
    if (!ok)
        err = e;
    return ok;
}

struct CtxScope
{
    bool on = false;
    explicit CtxScope(CUcontext ctx) { on = g_cu->cuCtxPushCurrent(ctx) == CUDA_SUCCESS; }
    ~CtxScope()
    {
        if (on)
        {
            CUcontext old = nullptr;
            g_cu->cuCtxPopCurrent(&old);
        }
    }
};

struct PktInfo
{
    int64_t off = 0;
    int     size = 0;
    bool    key = false;
};

struct PacketIndex
{
    std::vector<PktInfo> pkts;
    std::vector<int>     rank_to_dec, dec_to_rank, key_of, gop_end;
    std::vector<double>  rank_sec; // display time of each display index, seconds
    std::vector<uint8_t> extra;    // SPS/PPS (VPS/SPS/PPS) as Annex-B
    int                  nal_len = 4;
    int                  width = 0, height = 0;
    double               fps = 30.0;
    bool                 reorder = false;
    cudaVideoCodec       codec = cudaVideoCodec_H264;
    int                  first_key = 0;
    size_t               file_size = 0;
    int64_t              mtime_sec = 0;
    int64_t              mtime_nsec = 0;
};

constexpr size_t kMaxCachedIndices = 64;
std::mutex g_indexCacheMtx;
std::unordered_map<std::string, std::shared_ptr<const PacketIndex>> g_indexCache;

std::shared_ptr<const PacketIndex> LookupCachedIndex(const std::string& key, size_t fileSize, int64_t mtimeSec, int64_t mtimeNsec)
{
    std::lock_guard<std::mutex> lock(g_indexCacheMtx);
    auto it = g_indexCache.find(key);
    if (it != g_indexCache.end()
        && it->second->file_size == fileSize
        && it->second->mtime_sec == mtimeSec
        && it->second->mtime_nsec == mtimeNsec)
    {
        return it->second;
    }
    return nullptr;
}

void StoreCachedIndex(const std::string& key, const std::shared_ptr<const PacketIndex>& value)
{
    std::lock_guard<std::mutex> lock(g_indexCacheMtx);
    if (g_indexCache.size() >= kMaxCachedIndices)
        g_indexCache.clear();
    g_indexCache[key] = value;
}

void AppendStartCode(std::vector<uint8_t>& v)
{
    v.push_back(0);
    v.push_back(0);
    v.push_back(0);
    v.push_back(1);
}

} // namespace

struct Clip::Impl
{
    // ---- container index (shared immutable table, built once per file) ----
    std::shared_ptr<const PacketIndex> idx;
    bool                               idx_cached = false;
    uint8_t*                           map = nullptr;
    size_t                             map_size = 0;

    // ---- NVDEC ----
    CUcontext        ctx = nullptr;
    CUvideoparser    parser = nullptr;
    CUvideodecoder   dec = nullptr;
    int              coded_w = 0, coded_h = 0;
    bool             seq_ok = false;

    // ---- decode state ----
    int                  next_pkt = -1;  // decode index to feed next; -1 = needs a seek
    int                  last_out = -1;  // highest display index the parser has shown since the last seek
    bool                 sps_sent = false;
    bool                 force_reset = true;
    std::vector<uint8_t> abuf;

    // ---- the request being served (read by the display callback) ----
    int      want = -1;
    bool     got = false;
    bool     failed = false;
    uint64_t dst = 0;
    int      dst_pitch = 0, dst_uv_off = 0;

    std::string err;

    ~Impl()
    {
        if (g_cu)
        {
            CtxScope scope(ctx);
            if (parser)
                g_cv->cuvidDestroyVideoParser(parser);
            if (dec)
                g_cv->cuvidDestroyDecoder(dec);
        }
        if (map)
            munmap(map, map_size);
    }

    // ------------------------------------------------------------ index
    static bool ParseExtra(PacketIndex& pi, const AVCodecParameters* cp, std::string& err)
    {
        const uint8_t* e = cp->extradata;
        const int      n = cp->extradata_size;
        if (!e || n < 7 || e[0] != 1)
        {
            err = "no avcC/hvcC extradata";
            return false;
        }
        if (cp->codec_id == AV_CODEC_ID_H264)
        {
            pi.nal_len = (e[4] & 3) + 1;
            int p = 5, ns = e[p++] & 0x1f;
            for (int i = 0; i < ns && p + 2 <= n; ++i)
            {
                int l = (e[p] << 8) | e[p + 1];
                p += 2;
                if (p + l > n) return false;
                AppendStartCode(pi.extra);
                pi.extra.insert(pi.extra.end(), e + p, e + p + l);
                p += l;
            }
            if (p >= n) return false;
            int np = e[p++];
            for (int i = 0; i < np && p + 2 <= n; ++i)
            {
                int l = (e[p] << 8) | e[p + 1];
                p += 2;
                if (p + l > n) return false;
                AppendStartCode(pi.extra);
                pi.extra.insert(pi.extra.end(), e + p, e + p + l);
                p += l;
            }
            return true;
        }
        if (cp->codec_id == AV_CODEC_ID_HEVC)
        {
            if (n < 23) return false;
            pi.nal_len = (e[21] & 3) + 1;
            int p = 22, na = e[p++];
            for (int a = 0; a < na && p + 3 <= n; ++a)
            {
                p += 1;
                int cnt = (e[p] << 8) | e[p + 1];
                p += 2;
                for (int i = 0; i < cnt && p + 2 <= n; ++i)
                {
                    int l = (e[p] << 8) | e[p + 1];
                    p += 2;
                    if (p + l > n) return false;
                    AppendStartCode(pi.extra);
                    pi.extra.insert(pi.extra.end(), e + p, e + p + l);
                    p += l;
                }
            }
            return true;
        }
        return false;
    }

    bool BuildIndex(const char* path)
    {
        const int fd = open(path, O_RDONLY);
        if (fd < 0)
        {
            err = "open failed";
            return false;
        }
        struct stat sb;
        if (fstat(fd, &sb) != 0)
        {
            close(fd);
            err = "fstat failed";
            return false;
        }
        map_size = static_cast<size_t>(sb.st_size);
        const int64_t mtimeSec = static_cast<int64_t>(sb.st_mtim.tv_sec);
        const int64_t mtimeNsec = static_cast<int64_t>(sb.st_mtim.tv_nsec);
        map = static_cast<uint8_t*>(mmap(nullptr, map_size, PROT_READ, MAP_PRIVATE, fd, 0));
        close(fd);
        if (map == MAP_FAILED)
        {
            map = nullptr;
            err = "mmap failed";
            return false;
        }

        const std::string cacheKey(path);
        if (auto cached = LookupCachedIndex(cacheKey, map_size, mtimeSec, mtimeNsec))
        {
            idx = std::move(cached);
            idx_cached = true;
            return true;
        }

        AVFormatContext* fmt = nullptr;
        if (avformat_open_input(&fmt, path, nullptr, nullptr) < 0)
        {
            err = "avformat_open_input failed";
            return false;
        }
        struct FmtGuard { AVFormatContext** f; ~FmtGuard() { if (*f) avformat_close_input(f); } } guard{&fmt};

        if (!fmt->iformat || !std::strstr(fmt->iformat->name, "mov"))
        {
            err = "container is not MP4/MOV";
            return false;
        }
        if (avformat_find_stream_info(fmt, nullptr) < 0)
        {
            err = "avformat_find_stream_info failed";
            return false;
        }
        const int si = av_find_best_stream(fmt, AVMEDIA_TYPE_VIDEO, -1, -1, nullptr, 0);
        if (si < 0)
        {
            err = "no video stream";
            return false;
        }
        AVStream*          st = fmt->streams[si];
        AVCodecParameters* cp = st->codecpar;
        auto               pi = std::make_shared<PacketIndex>();
        pi->file_size = map_size;
        pi->mtime_sec = mtimeSec;
        pi->mtime_nsec = mtimeNsec;
        pi->width = cp->width;
        pi->height = cp->height;
        if (st->avg_frame_rate.num > 0 && st->avg_frame_rate.den > 0)
            pi->fps = av_q2d(st->avg_frame_rate);
        if (cp->codec_id == AV_CODEC_ID_H264)
            pi->codec = cudaVideoCodec_H264;
        else if (cp->codec_id == AV_CODEC_ID_HEVC)
            pi->codec = cudaVideoCodec_HEVC;
        else
        {
            err = "codec is not H.264/HEVC";
            return false;
        }
        if (cp->format != AV_PIX_FMT_YUV420P && cp->format != AV_PIX_FMT_YUVJ420P)
        {
            err = "not 8 bit 4:2:0";
            return false;
        }
        if (!ParseExtra(*pi, cp, err))
        {
            if (err.empty()) err = "could not read the parameter sets";
            return false;
        }

        std::vector<int64_t> pts;
        AVPacket*            pk = av_packet_alloc();
        bool                 pos_ok = true, pts_ok = true;
        while (av_read_frame(fmt, pk) >= 0)
        {
            if (pk->stream_index == si)
            {
                pi->pkts.push_back({pk->pos, pk->size, (pk->flags & AV_PKT_FLAG_KEY) != 0});
                const int64_t t = pk->pts != AV_NOPTS_VALUE ? pk->pts : pk->dts;
                if (t == AV_NOPTS_VALUE) pts_ok = false;
                pts.push_back(t);
                if (pk->pos < 0) pos_ok = false;
            }
            av_packet_unref(pk);
        }
        av_packet_free(&pk);
        if (pi->pkts.empty() || !pos_ok || !pts_ok)
        {
            err = "no packet table (positions or timestamps missing)";
            return false;
        }

        const int n = static_cast<int>(pi->pkts.size());
        pi->rank_to_dec.resize(n);
        pi->dec_to_rank.resize(n);
        for (int i = 0; i < n; ++i) pi->rank_to_dec[i] = i;
        std::stable_sort(pi->rank_to_dec.begin(), pi->rank_to_dec.end(), [&](int a, int b) { return pts[a] < pts[b]; });
        for (int r = 0; r < n; ++r) pi->dec_to_rank[pi->rank_to_dec[r]] = r;

        bool order_differs = false;
        for (int i = 0; i < n; ++i) if (pi->rank_to_dec[i] != i) { order_differs = true; break; }
        pi->reorder = cp->video_delay > 0 || order_differs;

        const int64_t start_ts = st->start_time != AV_NOPTS_VALUE ? st->start_time : 0;
        const double  tb = av_q2d(st->time_base);
        pi->rank_sec.resize(n);
        for (int r = 0; r < n; ++r) pi->rank_sec[r] = static_cast<double>(pts[pi->rank_to_dec[r]] - start_ts) * tb;

        pi->key_of.resize(n);
        pi->gop_end.resize(n);
        pi->first_key = 0;
        for (int i = 0; i < n; ++i) if (pi->pkts[i].key) { pi->first_key = i; break; }
        int cur = pi->first_key;
        for (int i = 0; i < n; ++i) { if (pi->pkts[i].key) cur = i; pi->key_of[i] = cur; }
        std::vector<int> keys;
        for (int i = 0; i < n; ++i) if (pi->pkts[i].key) keys.push_back(i);
        for (int i = 0; i < n; ++i)
        {
            auto it = std::upper_bound(keys.begin(), keys.end(), pi->key_of[i]);
            pi->gop_end[i] = (it == keys.end()) ? n : *it;
        }

        for (const PktInfo& p : pi->pkts)
        {
            if (p.off < 0 || static_cast<size_t>(p.off + p.size) > map_size)
            {
                err = "packet outside the file";
                return false;
            }
        }
        StoreCachedIndex(cacheKey, pi);
        idx = std::move(pi);
        idx_cached = false;
        return true;
    }

    // AVCC (length prefixed) -> Annex-B, optionally prefixed with the parameter sets.
    void ToAnnexB(int pktIdx, std::vector<uint8_t>& out, bool prepend_extra) const
    {
        out.clear();
        if (prepend_extra)
            out.insert(out.end(), idx->extra.begin(), idx->extra.end());
        const uint8_t* s = map + idx->pkts[pktIdx].off;
        const int      sz = idx->pkts[pktIdx].size;
        const int      nl = idx->nal_len;
        int            p = 0;
        while (p + nl <= sz)
        {
            uint32_t l = 0;
            for (int i = 0; i < nl; ++i) l = (l << 8) | s[p + i];
            p += nl;
            if (l == 0 || p + static_cast<int>(l) > sz) break;
            AppendStartCode(out);
            out.insert(out.end(), s + p, s + p + l);
            p += static_cast<int>(l);
        }
    }

    // ------------------------------------------------------------ cuvid callbacks
    static int CUDAAPI OnSequence(void* u, CUVIDEOFORMAT* f) { return static_cast<Impl*>(u)->HandleSequence(f); }
    static int CUDAAPI OnDecode(void* u, CUVIDPICPARAMS* p) { return static_cast<Impl*>(u)->HandleDecode(p); }
    static int CUDAAPI OnDisplay(void* u, CUVIDPARSERDISPINFO* d) { return static_cast<Impl*>(u)->HandleDisplay(d); }

    int HandleSequence(CUVIDEOFORMAT* f)
    {
        if (f->chroma_format != cudaVideoChromaFormat_420 || f->bit_depth_luma_minus8 != 0 || f->bit_depth_chroma_minus8 != 0)
        {
            err = "stream is not 8 bit 4:2:0";
            return 0;
        }
        if (g_cv->cuvidGetDecoderCaps)
        {
            CUVIDDECODECAPS caps = {};
            caps.eCodecType = f->codec;
            caps.eChromaFormat = f->chroma_format;
            caps.nBitDepthMinus8 = 0;
            if (g_cv->cuvidGetDecoderCaps(&caps) != CUDA_SUCCESS || !caps.bIsSupported || !(caps.nOutputFormatMask & (1u << cudaVideoSurfaceFormat_NV12)) ||
                f->coded_width > caps.nMaxWidth || f->coded_height > caps.nMaxHeight)
            {
                err = "NVDEC does not support this stream";
                return 0;
            }
        }
        const int surfaces = std::max<int>(f->min_num_decode_surfaces, 1);
        if (dec)
        {
            if (static_cast<int>(f->coded_width) == coded_w && static_cast<int>(f->coded_height) == coded_h)
            {
                seq_ok = true;
                return surfaces;
            }
            err = "the stream changes size";
            return 0;
        }

        CUVIDDECODECREATEINFO ci = {};
        ci.ulWidth = f->coded_width;
        ci.ulHeight = f->coded_height;
        ci.ulNumDecodeSurfaces = static_cast<unsigned>(surfaces);
        ci.CodecType = f->codec;
        ci.ChromaFormat = f->chroma_format;
        ci.ulCreationFlags = cudaVideoCreate_PreferCUVID;
        ci.bitDepthMinus8 = 0;
        ci.OutputFormat = cudaVideoSurfaceFormat_NV12;
        ci.DeinterlaceMode = cudaVideoDeinterlaceMode_Weave;
        ci.ulTargetWidth = f->coded_width;
        ci.ulTargetHeight = f->coded_height;
        ci.ulNumOutputSurfaces = 2;
        if (g_cv->cuvidCreateDecoder(&dec, &ci) != CUDA_SUCCESS)
        {
            dec = nullptr;
            err = "cuvidCreateDecoder failed";
            return 0;
        }
        coded_w = static_cast<int>(f->coded_width);
        coded_h = static_cast<int>(f->coded_height);
        seq_ok = true;
        return surfaces;
    }

    int HandleDecode(CUVIDPICPARAMS* p)
    {
        if (std::getenv("VD_NV_DEBUG")) std::fprintf(stderr, "[nv-dbg] DECODE idx=%d intra=%d\n", p->CurrPicIdx, p->intra_pic_flag);
        if (!dec)
            return 0;
        if (g_cv->cuvidDecodePicture(dec, p) != CUDA_SUCCESS)
        {
            err = "cuvidDecodePicture failed";
            failed = true;
            return 0;
        }
        return 1;
    }

    int HandleDisplay(CUVIDPARSERDISPINFO* di)
    {
        if (std::getenv("VD_NV_DEBUG")) std::fprintf(stderr, "[nv-dbg] DISPLAY ts=%lld want=%d got=%d idx=%d\n", (long long)di->timestamp, want, (int)got, di->picture_index);
        if (di->timestamp > last_out)
            last_out = static_cast<int>(di->timestamp);
        if (want < 0 || got || di->timestamp != want)
            return 1;

        CUVIDPROCPARAMS pp = {};
        pp.progressive_frame = di->progressive_frame;
        pp.second_field = di->repeat_first_field + 1;
        pp.top_field_first = di->top_field_first;
        pp.unpaired_field = di->repeat_first_field < 0;
        unsigned long long dp = 0;
        unsigned int       pitch = 0;
        if (g_cv->cuvidMapVideoFrame(dec, di->picture_index, &dp, &pitch, &pp) != CUDA_SUCCESS)
        {
            err = "cuvidMapVideoFrame failed";
            failed = true;
            return 0;
        }

        const int cw2 = ((idx->width + 1) / 2) * 2;
        const int ch = (idx->height + 1) / 2;
        CUDA_MEMCPY2D m = {};
        m.srcMemoryType = CU_MEMORYTYPE_DEVICE;
        m.dstMemoryType = CU_MEMORYTYPE_DEVICE;
        m.srcDevice = dp;
        m.srcPitch = pitch;
        m.dstDevice = dst;
        m.dstPitch = static_cast<size_t>(dst_pitch);
        m.WidthInBytes = static_cast<size_t>(idx->width);
        m.Height = static_cast<size_t>(idx->height);
        bool ok = g_cu->cuMemcpy2D(&m) == CUDA_SUCCESS;
        if (ok)
        {
            m.srcDevice = dp + static_cast<unsigned long long>(pitch) * static_cast<unsigned>((coded_h + 1) & ~1);
            m.dstDevice = dst + static_cast<unsigned long long>(dst_uv_off);
            m.WidthInBytes = static_cast<size_t>(cw2);
            m.Height = static_cast<size_t>(ch);
            ok = g_cu->cuMemcpy2D(&m) == CUDA_SUCCESS;
        }
        if (ok)
            ok = g_cu->cuStreamSynchronize(nullptr) == CUDA_SUCCESS; // the renderer reads this allocation right after we return
        g_cv->cuvidUnmapVideoFrame(dec, dp);
        if (!ok)
        {
            err = "copy of the decoded picture failed";
            failed = true;
            return 0;
        }
        got = true;
        return 1;
    }

    bool CreateParser()
    {
        CUVIDPARSERPARAMS pp = {};
        pp.CodecType = idx->codec;
        pp.ulMaxNumDecodeSurfaces = 1;
        pp.ulMaxDisplayDelay = idx->reorder ? 1 : 0;
        pp.pUserData = this;
        pp.pfnSequenceCallback = OnSequence;
        pp.pfnDecodePicture = OnDecode;
        pp.pfnDisplayPicture = OnDisplay;
        if (g_cv->cuvidCreateVideoParser(&parser, &pp) != CUDA_SUCCESS)
        {
            parser = nullptr;
            err = "cuvidCreateVideoParser failed";
            return false;
        }
        return true;
    }

    bool Feed(const uint8_t* data, int size, unsigned flags, int64_t ts)
    {
        CUVIDSOURCEDATAPACKET pk = {};
        pk.payload = data;
        pk.payload_size = static_cast<unsigned long>(size);
        pk.flags = flags | CUVID_PKT_TIMESTAMP;
        pk.timestamp = ts;
        if (!data || size == 0)
            pk.flags |= CUVID_PKT_ENDOFSTREAM;
        const CUresult r = g_cv->cuvidParseVideoData(parser, &pk);
        if (r != CUDA_SUCCESS || failed)
        {
            if (err.empty())
                err = "cuvidParseVideoData failed";
            return false;
        }
        return true;
    }

    // Opening a clip proves the whole chain works (the sequence callback creates the NVDEC decoder) before the caller commits to this path.
    bool Probe()
    {
        CtxScope scope(ctx);
        if (!scope.on)
        {
            err = "CUDA context could not be made current";
            return false;
        }
        ToAnnexB(idx->first_key, abuf, true);
        if (!Feed(abuf.data(), static_cast<int>(abuf.size()), CUVID_PKT_DISCONTINUITY | CUVID_PKT_ENDOFPICTURE, 0))
            return false;
        if (!seq_ok || !dec)
        {
            if (err.empty()) err = "NVDEC did not accept the stream";
            return false;
        }
        Feed(nullptr, 0, 0, 0); // flush the probe picture
        failed = false;
        next_pkt = -1;
        last_out = -1;
        sps_sent = false;
        force_reset = true;
        return true;
    }
};

Clip::Clip() = default;
Clip::~Clip() = default;

std::unique_ptr<Clip> Clip::Open(void* cuCtx, const char* path, std::string& err)
{
    if (!cuCtx || !path)
    {
        err = "bad arguments";
        return nullptr;
    }
    if (!LoadApis(err))
        return nullptr;

    std::unique_ptr<Clip> c(new Clip());
    c->p_.reset(new Impl());
    Impl& s = *c->p_;
    s.ctx = static_cast<CUcontext>(cuCtx);

    const auto t0 = std::chrono::steady_clock::now();
    if (!s.BuildIndex(path))
    {
        err = s.err;
        return nullptr;
    }
    const auto t1 = std::chrono::steady_clock::now();
    {
        CtxScope scope(s.ctx);
        if (!scope.on || !s.CreateParser())
        {
            err = s.err.empty() ? "CUDA context could not be made current" : s.err;
            return nullptr;
        }
    }
    if (!s.Probe())
    {
        err = s.err;
        return nullptr;
    }
    const auto t2 = std::chrono::steady_clock::now();
    std::fprintf(stderr, "[VideoDecoder] NVDEC direct: %zu packets %s in %.1f ms, decoder ready in %.1f ms (%s%s)\n", s.idx->pkts.size(),
                 s.idx_cached ? "reused from cache" : "indexed",
                 std::chrono::duration<double, std::milli>(t1 - t0).count(), std::chrono::duration<double, std::milli>(t2 - t1).count(),
                 s.idx->codec == cudaVideoCodec_HEVC ? "HEVC" : "H.264", s.idx->reorder ? ", B-frames" : "");
    return c;
}

int    Clip::width() const { return p_->idx->width; }
int    Clip::height() const { return p_->idx->height; }
int    Clip::frameCount() const { return static_cast<int>(p_->idx->pkts.size()); }
double Clip::fps() const { return p_->idx->fps; }
double Clip::ptsOf(int rank) const { return p_->idx->rank_sec[static_cast<size_t>(std::clamp(rank, 0, frameCount() - 1))]; }
const std::string& Clip::error() const { return p_->err; }

int Clip::rankFor(double seconds, double slack) const
{
    const std::vector<double>& v = p_->idx->rank_sec;
    auto it = std::upper_bound(v.begin(), v.end(), seconds + slack);
    return it == v.begin() ? 0 : static_cast<int>(it - v.begin()) - 1;
}

bool Clip::decode(int rank, uint64_t dst, int pitch, int uvOffset)
{
    Impl& s = *p_;
    const PacketIndex& pi = *s.idx;
    const int n = static_cast<int>(pi.pkts.size());
    if (rank < 0 || rank >= n)
    {
        s.err = "picture index out of range";
        return false;
    }
    CtxScope scope(s.ctx);
    if (!scope.on)
    {
        s.err = "CUDA context could not be made current";
        return false;
    }

    s.want = rank;
    s.got = false;
    s.failed = false;
    s.err.clear();
    s.dst = dst;
    s.dst_pitch = pitch;
    s.dst_uv_off = uvOffset;

    const int  tdi = pi.rank_to_dec[rank];
    const int  key = pi.key_of[tdi], gend = pi.gop_end[tdi];
    // Keep feeding when the decoder is inside this picture's GOP and has not shown this picture yet (it shows pictures in display order).
    const bool cont = s.next_pkt >= key && s.next_pkt < gend && (s.next_pkt <= tdi || rank > s.last_out);
    const int  start = cont ? s.next_pkt : key;
    const bool long_gop = (gend - key) > 1;

    bool ok = false;
    for (int p = start; p < gend && !ok; ++p)
    {
        const bool first_seek = (p == start) && !cont;
        // A seek into a multi-frame GOP needs the parser reset and fresh parameter sets. For an all-intra stream every picture is its own IDR and a reset per
        // picture would make cuvid re-initialise the parser (~6 ms), so it is only sent when the GOP is longer than one picture (or after a flush).
        const bool reset = first_seek && (long_gop || s.force_reset);
        if (first_seek)
            s.last_out = -1;
        s.ToAnnexB(p, s.abuf, reset || !s.sps_sent);
        s.sps_sent = true;
        if (reset)
            s.force_reset = false;
        // cuvid drops the picture when DISCONTINUITY and ENDOFPICTURE arrive on the same packet of an all-intra stream (verified on 1080p H.264, no
        // picture callback fires). A single-picture GOP is its own IDR with fresh parameter sets, so it needs no discontinuity flag.
        const unsigned flags = ((reset && long_gop) ? CUVID_PKT_DISCONTINUITY : 0u) | (pi.reorder ? 0u : CUVID_PKT_ENDOFPICTURE);
        if (std::getenv("VD_NV_DEBUG")) std::fprintf(stderr, "[nv-dbg] FEED p=%d rank=%d reset=%d flags=0x%x bytes=%zu want=%d\n", p, pi.dec_to_rank[p], (int)reset, flags, s.abuf.size(), s.want);
        if (!s.Feed(s.abuf.data(), static_cast<int>(s.abuf.size()), flags, pi.dec_to_rank[p]))
        {
            s.next_pkt = -1;
            s.force_reset = true;
            s.want = -1;
            return false;
        }
        s.next_pkt = p + 1;
        ok = s.got;
    }
    if (!ok)
    {
        // pictures are reordered: the wanted one can still be inside the parser
        s.Feed(nullptr, 0, 0, 0);
        s.next_pkt = -1;
        s.force_reset = true;
        s.sps_sent = false;
        ok = s.got && !s.failed;
        if (!ok && s.err.empty())
            s.err = "the picture was not produced";
    }
    s.want = -1;
    return ok;
}

} // namespace vdnv
