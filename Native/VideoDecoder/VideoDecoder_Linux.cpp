// VideoDecoder_Linux.cpp - FFmpeg backend for VideoDecoder on Linux.
// Hardware-accelerated decode (CUDA/NVDEC first, then VAAPI, with CPU fallback),
// Windows-identical keyframe-index seeking, and direct NV12/I420 output for GPU YUV->RGB conversion.
#include "VideoDecoder.h"
#include "NvdecDirect.h"

extern "C" {
#include <libavcodec/avcodec.h>
#include <libavformat/avformat.h>
#include <libavutil/hwcontext.h>
#include <libavutil/imgutils.h>
#include <libavutil/rational.h>
#include <libswscale/swscale.h>
#if defined(__has_include)
#  if __has_include(<cuda.h>)
#    include <libavutil/hwcontext_cuda.h>
#    define VD_HAVE_CUDA 1
#  endif
#endif
}
#ifdef VD_HAVE_CUDA
#  include <dlfcn.h>
#  include <unistd.h>
#endif

#include <algorithm>
#include <atomic>
#include <chrono>
#include <cmath>
#include <cstdint>
#include <cstdio>
#include <cstdlib>
#include <cstring>
#include <memory>
#include <mutex>
#include <string>
#include <vector>


// ---------------------------------------------------------------- zero-copy device output (NVDEC -> CUDA -> Vulkan)
// With FFmpeg's CUDA hwaccel the decoded NV12 picture already sits in VRAM. Instead of copying it to the CPU (and the renderer copying it back), vd_get_frame_dev
// copies it device-to-device into a CUDA allocation that the renderer imports into Vulkan through an fd (no CPU, no PCIe). Everything else (vd_get_frame) is unchanged:
// when only the device copy of the current picture exists, vd_get_frame downloads it on demand. SPARKYEDIT_ZERO_COPY=0 turns the whole thing off.
#ifdef VD_HAVE_CUDA
#define VD_STR2(x) #x
#define VD_STR(x) VD_STR2(x)
#define VD_CU_FUNCS(X) \
    X(cuCtxPushCurrent) X(cuCtxPopCurrent) X(cuCtxGetDevice) X(cuDeviceGetUuid) \
    X(cuMemGetAllocationGranularity) X(cuMemCreate) X(cuMemAddressReserve) X(cuMemMap) X(cuMemSetAccess) \
    X(cuMemExportToShareableHandle) X(cuMemUnmap) X(cuMemAddressFree) X(cuMemRelease) \
    X(cuMemcpy2D) X(cuMemcpy2DAsync) X(cuStreamSynchronize)

struct VdCuApi
{
    bool  ok = false;
#define VD_X(n) decltype(&n) n##_ = nullptr;
    VD_CU_FUNCS(VD_X)
#undef VD_X
};

static VdCuApi& CuApi()
{
    static VdCuApi api;
    static std::once_flag once;
    std::call_once(once, [] {
        void* lib = dlopen("libcuda.so.1", RTLD_NOW | RTLD_GLOBAL);
        if (!lib)
            return;
        bool all = true;
#define VD_X(n) api.n##_ = reinterpret_cast<decltype(&n)>(dlsym(lib, VD_STR(n))); all = all && api.n##_;
        VD_CU_FUNCS(VD_X)
#undef VD_X
        api.ok = all;
    });
    return api;
}

struct CuScope
{
    VdCuApi& a;
    bool     on = false;
    CuScope(VdCuApi& api, CUcontext ctx) : a(api) { on = a.cuCtxPushCurrent_(ctx) == CUDA_SUCCESS; }
    ~CuScope() { if (on) { CUcontext old = nullptr; a.cuCtxPopCurrent_(&old); } }
};

constexpr int kDevRing = 6; // device pictures kept per clip (the renderer reads one a frame later at most)

struct VdDevSlot
{
    CUdeviceptr                ptr = 0;
    CUmemGenericAllocationHandle h = 0;
    int                        fd = -1;
    unsigned long long         id = 0;
    unsigned long long         pic_id = 0; // changes with every picture written into the slot
    double                     pts = 0.0;
};
#endif

static thread_local std::string g_vdLastError;

static void SetErr(const std::string& msg)
{
    g_vdLastError = msg;
}

static std::string AvErr(int err)
{
    char buf[AV_ERROR_MAX_STRING_SIZE] = {};
    av_strerror(err, buf, sizeof(buf));
    return std::string(buf);
}

// Must match SRLayout in Native/SceneRenderer/SceneRenderer.h and PictureLayoutOf in LayerDecoder.cs.
constexpr int kLayoutBgra = 0;
constexpr int kLayoutNv12 = 1;
constexpr int kLayoutI420 = 2;

constexpr int kDxgiBgra = 87;         // DXGI_FORMAT_B8G8R8A8_UNORM
constexpr int kDxgiNv12 = 103;        // DXGI_FORMAT_NV12
constexpr int kDxgiI420 = 0x30323449; // 'I420' FourCC

struct VdRingSlot
{
    std::vector<uint8_t> pixels;
    int                  w = 0;
    int                  h = 0;
    int                  layout = kLayoutBgra;
    int                  dxgi_format = kDxgiBgra;
    double               pts = 0.0;
    unsigned long long   rgb_id = 0;
};

struct VdClip
{
    VdDecoder*       owner = nullptr;
    AVFormatContext* fmt = nullptr;
    const AVCodec*   dec = nullptr;
    AVCodecContext*  codec = nullptr;      // hardware (when hw_active) or threaded software
    AVCodecContext*  codec_fast = nullptr; // all-intra CPU-only low-latency decoder (no frame threads)
    AVCodecContext*  active = nullptr;     // last decoder used (flushed when switching)
    SwsContext*      sws = nullptr;
    int              sws_w = 0;
    int              sws_h = 0;
    int              sws_fmt = AV_PIX_FMT_NONE;
    int              stream_idx = -1;
    AVRational       time_base{1, 1000};
    int64_t          start_ts = 0;
    double           fps = 30.0;
    double           duration = 0.0;
    double           display_aspect = 16.0 / 9.0;
    int              width = 0;
    int              height = 0;
    AVFrame*         frame = nullptr;
    AVFrame*         swframe = nullptr;
    AVPacket*        pkt = nullptr;

    bool                  all_intra = false;
    std::vector<int64_t>  key_ts;
    bool                  hw_active = false;
    AVPixelFormat         hw_pix_fmt = AV_PIX_FMT_NONE;

    VdRingSlot       ring[VD_FRAME_RING];
    int              cur_slot = 0;
    double           cur_pts = -1.0;
    bool             has_frame = false;
    bool             cur_host_valid = true; // the picture of cur_slot holds its pixels in host memory
    int              cur_dev = -1;          // >= 0: the current picture also lives in devring[cur_dev]
    std::unique_ptr<vdnv::Clip> nv;         // direct NVDEC decoder (NvdecDirect.cpp), the primary path when nv_active; FFmpeg stays as the fallback
    bool             nv_active = false;
    // LIVE decoder state of this clip, readable from any thread without the decoder lock (vd_clip_decoder). Updated by UpdateKind() at every point where it can change.
    std::atomic<int>       dec_kind{0};     // VD_DEC_* (VideoDecoder.h)
    std::atomic<long long> last_use_ms{0};  // steady-clock ms of the last vd_get_frame / vd_get_frame_dev on this clip (0 = never)
    std::mutex             reason_mtx;
    std::string            dec_reason;      // why this clip is NOT on NVDEC direct (empty when it is)
    int              cur_rank = -1;         // nv path: display index of the current picture
#ifdef VD_HAVE_CUDA
    VdDevSlot        devring[kDevRing];
    int              dev_next = 0;
    int              dev_w = 0, dev_h = 0;
    int              dev_pitch = 0, dev_uv_off = 0;
    size_t           dev_alloc = 0, dev_bytes = 0;
#endif
};

struct VdDecoder
{
    std::mutex           mtx;
    std::string          gpu_name = "CPU (no hardware decoder)";
    std::vector<VdClip*> clips;
    uint64_t             next_id = 1;

    AVBufferRef*         hw_dev = nullptr;
    AVHWDeviceType       hw_type = AV_HWDEVICE_TYPE_NONE;
#ifdef VD_HAVE_CUDA
    CUcontext            cu_ctx = nullptr;
    CUstream             cu_stream = nullptr;
    bool                 zc_ok = false;  // device output possible (CUDA hwaccel + libcuda + uuid known)
    unsigned char        uuid[16] = {};
    unsigned long long   next_dev_id = 1;
#endif
};

static long long NowMs()
{
    return std::chrono::duration_cast<std::chrono::milliseconds>(std::chrono::steady_clock::now().time_since_epoch()).count();
}

// Recomputes the clip's decoder kind from the REAL state (nv_active / hw_active), never from what was intended, and stores the reason it is not on NVDEC direct.
// Call it after every change of nv_active or hw_active. `reason` = nullptr keeps the previous reason.
static void UpdateKind(VdClip* c, const char* reason)
{
    int kind = VD_DEC_CPU;
    if (c->nv_active)
        kind = VD_DEC_NVDEC_DIRECT;
    else if (c->hw_active)
        kind = (c->owner && c->owner->hw_type == AV_HWDEVICE_TYPE_CUDA) ? VD_DEC_FFMPEG_CUDA : VD_DEC_FFMPEG_VAAPI;
    {
        std::lock_guard<std::mutex> lk(c->reason_mtx);
        if (kind == VD_DEC_NVDEC_DIRECT)
            c->dec_reason.clear();
        else if (reason)
            c->dec_reason = reason;
    }
    c->dec_kind.store(kind);
}


#ifdef VD_HAVE_CUDA
static void FreeDevRing(VdClip* c)
{
    VdDecoder* d = c->owner;
    if (!d || !d->zc_ok || c->dev_alloc == 0)
        return;
    VdCuApi& a = CuApi();
    {
        CuScope scope(a, d->cu_ctx);
        for (VdDevSlot& s : c->devring)
        {
            if (s.ptr)
            {
                a.cuMemUnmap_(s.ptr, c->dev_alloc);
                a.cuMemAddressFree_(s.ptr, c->dev_alloc);
            }
            if (s.h)
                a.cuMemRelease_(s.h);
            if (s.fd >= 0)
                close(s.fd);
            s = VdDevSlot{};
        }
    }
    c->dev_alloc = 0;
    c->dev_w = c->dev_h = 0;
    c->cur_dev = -1;
}

static int AlignUp(int v, int a) { return (v + a - 1) / a * a; }

// Makes the clip's device ring (kDevRing exportable CUDA allocations, one NV12 picture each: Y plane, then the interleaved UV plane at dev_uv_off, both rows dev_pitch apart).
static bool EnsureDevRing(VdClip* c, int w, int h)
{
    VdDecoder* d = c->owner;
    if (!d->zc_ok)
        return false;
    if (c->dev_alloc != 0 && c->dev_w == w && c->dev_h == h)
        return true;
    FreeDevRing(c);

    VdCuApi& a = CuApi();
    CuScope scope(a, d->cu_ctx);
    if (!scope.on)
        return false;

    CUdevice dev = 0;
    if (a.cuCtxGetDevice_(&dev) != CUDA_SUCCESS)
        return false;
    CUmemAllocationProp prop = {};
    prop.type = CU_MEM_ALLOCATION_TYPE_PINNED;
    prop.requestedHandleTypes = CU_MEM_HANDLE_TYPE_POSIX_FILE_DESCRIPTOR;
    prop.location.type = CU_MEM_LOCATION_TYPE_DEVICE;
    prop.location.id = dev;
    size_t gran = 0;
    if (a.cuMemGetAllocationGranularity_(&gran, &prop, CU_MEM_ALLOC_GRANULARITY_MINIMUM) != CUDA_SUCCESS || gran == 0)
        return false;

    const int pitch = AlignUp(w, 256);
    const int ch = (h + 1) / 2;
    const int uvOff = AlignUp(pitch * h, 256);
    const size_t bytes = static_cast<size_t>(uvOff) + static_cast<size_t>(pitch) * static_cast<size_t>(ch);
    const size_t alloc = (bytes + gran - 1) / gran * gran;

    bool ok = true;
    for (VdDevSlot& s : c->devring)
    {
        CUmemAccessDesc access = {};
        access.location = prop.location;
        access.flags = CU_MEM_ACCESS_FLAGS_PROT_READWRITE;
        if (a.cuMemCreate_(&s.h, alloc, &prop, 0) != CUDA_SUCCESS) { s.h = 0; ok = false; break; }
        if (a.cuMemAddressReserve_(&s.ptr, alloc, 0, 0, 0) != CUDA_SUCCESS) { s.ptr = 0; ok = false; break; }
        if (a.cuMemMap_(s.ptr, alloc, 0, s.h, 0) != CUDA_SUCCESS) { a.cuMemAddressFree_(s.ptr, alloc); s.ptr = 0; ok = false; break; }
        if (a.cuMemSetAccess_(s.ptr, alloc, &access, 1) != CUDA_SUCCESS) { ok = false; break; }
        int fd = -1;
        if (a.cuMemExportToShareableHandle_(&fd, s.h, CU_MEM_HANDLE_TYPE_POSIX_FILE_DESCRIPTOR, 0) != CUDA_SUCCESS || fd < 0) { ok = false; break; }
        s.fd = fd;
        s.id = d->next_dev_id++;
    }
    c->dev_alloc = alloc; // set before a failure cleanup so FreeDevRing releases what was made
    if (!ok)
    {
        FreeDevRing(c);
        d->zc_ok = false; // do not try again on this decoder
        std::fprintf(stderr, "[VideoDecoder] zero-copy device buffers could not be created, using host copies\n");
        return false;
    }
    c->dev_w = w;
    c->dev_h = h;
    c->dev_pitch = pitch;
    c->dev_uv_off = uvOff;
    c->dev_bytes = bytes;
    return true;
}

// Copies a CUDA NV12 AVFrame into the next device slot (device to device, on FFmpeg's own stream). Returns the slot index or -1.
static int StoreDevice(VdClip* c, AVFrame* src, double pts, int w, int h)
{
    VdDecoder* d = c->owner;
    if (!EnsureDevRing(c, w, h))
        return -1;
    VdCuApi& a = CuApi();
    CuScope scope(a, d->cu_ctx);
    if (!scope.on)
        return -1;

    const int idx = c->dev_next;
    VdDevSlot& s = c->devring[idx];
    const int cw = (w + 1) / 2, ch = (h + 1) / 2;

    CUDA_MEMCPY2D m = {};
    m.srcMemoryType = CU_MEMORYTYPE_DEVICE;
    m.dstMemoryType = CU_MEMORYTYPE_DEVICE;
    m.srcDevice = reinterpret_cast<CUdeviceptr>(src->data[0]);
    m.srcPitch = static_cast<size_t>(src->linesize[0]);
    m.dstDevice = s.ptr;
    m.dstPitch = static_cast<size_t>(c->dev_pitch);
    m.WidthInBytes = static_cast<size_t>(w);
    m.Height = static_cast<size_t>(h);
    if (a.cuMemcpy2DAsync_(&m, d->cu_stream) != CUDA_SUCCESS)
        return -1;
    m.srcDevice = reinterpret_cast<CUdeviceptr>(src->data[1]);
    m.srcPitch = static_cast<size_t>(src->linesize[1]);
    m.dstDevice = s.ptr + static_cast<size_t>(c->dev_uv_off);
    m.WidthInBytes = static_cast<size_t>(cw) * 2u;
    m.Height = static_cast<size_t>(ch);
    if (a.cuMemcpy2DAsync_(&m, d->cu_stream) != CUDA_SUCCESS)
        return -1;
    if (a.cuStreamSynchronize_(d->cu_stream) != CUDA_SUCCESS)
        return -1;

    c->dev_next = (idx + 1) % kDevRing;
    s.pts = pts;
    s.pic_id = c->owner->next_id++;
    return idx;
}

// Downloads devring[idx] into the host ring slot `slot` in the packed NV12 layout the host path always produced.
static bool DownloadDevice(VdClip* c, int idx, VdRingSlot& slot)
{
    VdDecoder* d = c->owner;
    VdCuApi& a = CuApi();
    CuScope scope(a, d->cu_ctx);
    if (!scope.on)
        return false;
    const VdDevSlot& s = c->devring[idx];
    const int w = c->dev_w, h = c->dev_h, cw = (w + 1) / 2, ch = (h + 1) / 2;
    const size_t yBytes = static_cast<size_t>(w) * static_cast<size_t>(h);
    slot.pixels.resize(yBytes + static_cast<size_t>(cw) * 2u * static_cast<size_t>(ch));

    CUDA_MEMCPY2D m = {};
    m.srcMemoryType = CU_MEMORYTYPE_DEVICE;
    m.dstMemoryType = CU_MEMORYTYPE_HOST;
    m.srcDevice = s.ptr;
    m.srcPitch = static_cast<size_t>(c->dev_pitch);
    m.dstHost = slot.pixels.data();
    m.dstPitch = static_cast<size_t>(w);
    m.WidthInBytes = static_cast<size_t>(w);
    m.Height = static_cast<size_t>(h);
    if (a.cuMemcpy2D_(&m) != CUDA_SUCCESS)
        return false;
    m.srcDevice = s.ptr + static_cast<size_t>(c->dev_uv_off);
    m.dstHost = slot.pixels.data() + yBytes;
    m.dstPitch = static_cast<size_t>(cw) * 2u;
    m.WidthInBytes = static_cast<size_t>(cw) * 2u;
    m.Height = static_cast<size_t>(ch);
    if (a.cuMemcpy2D_(&m) != CUDA_SUCCESS)
        return false;
    slot.w = w;
    slot.h = h;
    slot.pts = s.pts;
    slot.rgb_id = s.pic_id;
    slot.layout = kLayoutNv12;
    slot.dxgi_format = kDxgiNv12;
    return true;
}
#endif

static void FreeClipResources(VdClip* c)
{
    if (!c)
        return;
    c->nv.reset();
#ifdef VD_HAVE_CUDA
    FreeDevRing(c);
#endif
    if (c->sws)
    {
        sws_freeContext(c->sws);
        c->sws = nullptr;
    }
    if (c->frame)
        av_frame_free(&c->frame);
    if (c->swframe)
        av_frame_free(&c->swframe);
    if (c->pkt)
        av_packet_free(&c->pkt);
    if (c->codec)
        avcodec_free_context(&c->codec);
    if (c->codec_fast)
        avcodec_free_context(&c->codec_fast);
    c->active = nullptr;
    if (c->fmt)
        avformat_close_input(&c->fmt);
}

static double FramePtsSeconds(const VdClip* c, const AVFrame* f)
{
    int64_t ts = f->best_effort_timestamp;
    if (ts == AV_NOPTS_VALUE)
        ts = f->pts;
    if (ts == AV_NOPTS_VALUE)
        return 0.0;
    return static_cast<double>(ts - c->start_ts) * av_q2d(c->time_base);
}

static void FillOutput(const VdClip* c, const VdRingSlot& slot, VdFrame* out)
{
    std::memset(out, 0, sizeof(*out));
    out->pts               = slot.pts;
    out->width             = slot.w;
    out->height            = slot.h;
    out->display_aspect    = c->display_aspect;
    out->rgb_texture       = const_cast<uint8_t*>(slot.pixels.data());
    out->rgb_dxgi_format   = 0; // C# GpuVideoFrame has HasAlpha at this offset
    out->rgb_shared_handle = nullptr;
    out->fence_value       = 0;
    out->rgb_id            = slot.rgb_id;
    out->yuv_format        = slot.layout; // 0 = BGRA, 1 = NV12, 2 = I420
}

// ---------------------------------------------------------------- keyframe index

static int IndexCount(AVStream* st)
{
#if LIBAVFORMAT_VERSION_MAJOR >= 59
    return avformat_index_get_entries_count(st);
#else
    return st->nb_index_entries;
#endif
}

static const AVIndexEntry* IndexAt(AVStream* st, int i)
{
#if LIBAVFORMAT_VERSION_MAJOR >= 59
    return avformat_index_get_entry(st, i);
#else
    return &st->index_entries[i];
#endif
}

static void ReadKeyframeIndex(VdClip* c, AVStream* st)
{
    c->key_ts.clear();
    c->all_intra = false;
    const int n = IndexCount(st);
    if (n <= 0)
        return;

    c->key_ts.reserve(static_cast<size_t>(n));
    int keys = 0;
    for (int i = 0; i < n; ++i)
    {
        const AVIndexEntry* e = IndexAt(st, i);
        if (e && (e->flags & AVINDEX_KEYFRAME))
        {
            c->key_ts.push_back(e->timestamp);
            ++keys;
        }
    }
    c->all_intra = (n > 1 && keys == n);
    std::sort(c->key_ts.begin(), c->key_ts.end());
}

// Seconds (relative to start_ts) of the last keyframe at or before `seconds`; -1 when there is no index.
static double KeyframeBefore(const VdClip* c, double seconds)
{
    if (c->key_ts.empty())
        return -1.0;
    const double tb = av_q2d(c->time_base);
    const int64_t ts = static_cast<int64_t>(std::floor(seconds / tb)) + c->start_ts;
    auto it = std::upper_bound(c->key_ts.begin(), c->key_ts.end(), ts);
    const int64_t kf = (it == c->key_ts.begin()) ? c->key_ts.front() : *(it - 1);
    return static_cast<double>(kf - c->start_ts) * tb;
}

// ---------------------------------------------------------------- hardware decoding

static bool HardwareWanted()
{
    const char* env = std::getenv("SPARKY_HWDEC"); // SPARKY_HWDEC=0 disables hardware decoding
    return !(env && env[0] == '0');
}

static void InitHardwareDevice(VdDecoder* d)
{
    if (!HardwareWanted())
    {
        std::fprintf(stderr, "[VideoDecoder] hardware decoding disabled (SPARKY_HWDEC=0)\n");
        return;
    }

    // The graphics card chosen in Settings: SPARKYEDIT_CUDA_DEVICE = CUDA index of an NVIDIA card (NVDEC), SPARKYEDIT_VAAPI_DEVICE = render node of any
    // other card (VAAPI, e.g. /dev/dri/renderD129). Unset = the default device. A chosen non-NVIDIA card tries VAAPI first; the other API stays the fallback.
    const char* cudaDevice  = std::getenv("SPARKYEDIT_CUDA_DEVICE");
    const char* vaapiDevice = std::getenv("SPARKYEDIT_VAAPI_DEVICE");
    if (cudaDevice && !*cudaDevice)
        cudaDevice = nullptr;
    if (vaapiDevice && !*vaapiDevice)
        vaapiDevice = nullptr;

    AVHWDeviceType order[] = { AV_HWDEVICE_TYPE_CUDA, AV_HWDEVICE_TYPE_VAAPI };
    if (vaapiDevice && !cudaDevice)
        std::swap(order[0], order[1]);

    for (AVHWDeviceType type : order)
    {
        const char* device = type == AV_HWDEVICE_TYPE_CUDA ? cudaDevice : vaapiDevice;
        AVBufferRef* dev = nullptr;
        if (av_hwdevice_ctx_create(&dev, type, device, nullptr, 0) >= 0 && dev)
        {
            d->hw_dev = dev;
            d->hw_type = type;
            // The device only. WHICH decoder a clip uses is per clip and live (vd_clip_decoder); a device-wide name must not claim one.
            d->gpu_name = std::string(type == AV_HWDEVICE_TYPE_CUDA ? "NVIDIA CUDA" : "VAAPI") + (device ? std::string(" ") + device : std::string());
            std::fprintf(stderr, "[VideoDecoder] hardware decoding: %s%s%s\n", av_hwdevice_get_type_name(type), device ? " on device " : "", device ? device : "");
#ifdef VD_HAVE_CUDA
            if (type == AV_HWDEVICE_TYPE_CUDA)
            {
                const char* zcEnv = std::getenv("SPARKYEDIT_ZERO_COPY");
                VdCuApi& a = CuApi();
                if (a.ok && !(zcEnv && zcEnv[0] == '0'))
                {
                    AVCUDADeviceContext* cc = static_cast<AVCUDADeviceContext*>(reinterpret_cast<AVHWDeviceContext*>(dev->data)->hwctx);
                    d->cu_ctx = cc->cuda_ctx;
                    d->cu_stream = cc->stream;
                    CuScope scope(a, d->cu_ctx);
                    CUdevice cd = 0;
                    CUuuid uuid = {};
                    if (scope.on && a.cuCtxGetDevice_(&cd) == CUDA_SUCCESS && a.cuDeviceGetUuid_(&uuid, cd) == CUDA_SUCCESS)
                    {
                        std::memcpy(d->uuid, uuid.bytes, 16);
                        d->zc_ok = true;
                        std::fprintf(stderr, "[VideoDecoder] zero-copy device output available (CUDA -> Vulkan)\n");
                    }
                }
            }
#endif
            return;
        }
        if (device)
            std::fprintf(stderr, "[VideoDecoder] %s device '%s' could not be opened\n", av_hwdevice_get_type_name(type), device);
    }
    std::fprintf(stderr, "[VideoDecoder] no hardware decoder available, decoding on the CPU\n");
}

static AVPixelFormat GetHwFormat(AVCodecContext* ctx, const AVPixelFormat* fmts)
{
    const VdClip* c = static_cast<const VdClip*>(ctx->opaque);
    for (const AVPixelFormat* p = fmts; *p != AV_PIX_FMT_NONE; ++p)
    {
        if (c && *p == c->hw_pix_fmt)
            return *p;
    }
    return AV_PIX_FMT_NONE;
}

static bool AttachHardware(VdClip* c, AVCodecContext* cx)
{
    if (!c->owner->hw_dev)
        return false;

    AVPixelFormat pixFmt = AV_PIX_FMT_NONE;
    for (int i = 0;; ++i)
    {
        const AVCodecHWConfig* cfg = avcodec_get_hw_config(c->dec, i);
        if (!cfg)
            break;
        if ((cfg->methods & AV_CODEC_HW_CONFIG_METHOD_HW_DEVICE_CTX) && cfg->device_type == c->owner->hw_type)
        {
            pixFmt = cfg->pix_fmt;
            break;
        }
    }
    if (pixFmt == AV_PIX_FMT_NONE)
        return false;

    cx->hw_device_ctx = av_buffer_ref(c->owner->hw_dev);
    if (!cx->hw_device_ctx)
        return false;
    c->hw_pix_fmt = pixFmt;
    cx->opaque = c;
    cx->get_format = GetHwFormat;
    return true;
}

static AVCodecContext* OpenCodec(VdClip* c, bool hardware, bool lowLatency)
{
    AVStream* st = c->fmt->streams[c->stream_idx];
    AVCodecContext* cx = avcodec_alloc_context3(c->dec);
    if (!cx)
        return nullptr;
    if (avcodec_parameters_to_context(cx, st->codecpar) < 0)
    {
        avcodec_free_context(&cx);
        return nullptr;
    }

    if (hardware)
    {
        if (!AttachHardware(c, cx))
        {
            avcodec_free_context(&cx);
            return nullptr;
        }
        cx->thread_count = 1;
        cx->extra_hw_frames = 8;
    }
    else if (lowLatency)
    {
        cx->flags |= AV_CODEC_FLAG_LOW_DELAY;
        cx->thread_type = FF_THREAD_SLICE;
        cx->thread_count = 0;
    }
    else
    {
        cx->thread_count = 0; // auto threads
    }

    if (avcodec_open2(cx, c->dec, nullptr) < 0)
    {
        avcodec_free_context(&cx);
        return nullptr;
    }
    return cx;
}

static bool SwitchToSoftware(VdClip* c)
{
    std::fprintf(stderr, "[VideoDecoder] hardware decoding failed for this clip, switching to the CPU\n");
    if (c->codec)
        avcodec_free_context(&c->codec);
    if (c->codec_fast)
        avcodec_free_context(&c->codec_fast);
    c->active = nullptr;
    c->hw_active = false;
    c->has_frame = false;
    c->cur_dev = -1;
    c->cur_host_valid = true;
    UpdateKind(c, "hardware decoding failed for this clip, it now decodes on the CPU");

    c->codec = OpenCodec(c, false, false);
    if (!c->codec)
        return false;
    if (c->all_intra)
        c->codec_fast = OpenCodec(c, false, true);
    return true;
}

// ---------------------------------------------------------------- frame packing (NV12 / I420 direct, BGRA fallback)

static void CopyPlane(uint8_t* dst, const uint8_t* src, int rowBytes, int rows, int srcStride)
{
    if (srcStride == rowBytes)
    {
        std::memcpy(dst, src, static_cast<size_t>(rowBytes) * static_cast<size_t>(rows));
        return;
    }
    for (int y = 0; y < rows; ++y)
    {
        std::memcpy(dst + static_cast<size_t>(y) * rowBytes, src + static_cast<size_t>(y) * srcStride, static_cast<size_t>(rowBytes));
    }
}

static bool StoreFrame(VdClip* c, AVFrame* src, double pts)
{
    if (!src || src->width <= 0 || src->height <= 0)
        return false;

    const int w = c->width > 0 ? c->width : src->width;
    const int h = c->height > 0 ? c->height : src->height;
    const AVPixelFormat srcFmt = static_cast<AVPixelFormat>(src->format);

    c->cur_slot = (c->cur_slot + 1) % VD_FRAME_RING;
    VdRingSlot& slot = c->ring[c->cur_slot];
    slot.w      = w;
    slot.h      = h;
    slot.pts    = pts;
    slot.rgb_id = c->owner->next_id++;

    if (srcFmt == AV_PIX_FMT_NV12 && src->width == w && src->height == h)
    {
        const int ch = (h + 1) / 2;
        const size_t yBytes = static_cast<size_t>(w) * static_cast<size_t>(h);
        const size_t uvBytes = static_cast<size_t>(w) * static_cast<size_t>(ch);
        slot.pixels.resize(yBytes + uvBytes);
        CopyPlane(slot.pixels.data(), src->data[0], w, h, src->linesize[0]);
        CopyPlane(slot.pixels.data() + yBytes, src->data[1], w, ch, src->linesize[1]);
        slot.layout = kLayoutNv12;
        slot.dxgi_format = kDxgiNv12;
    }
    else if ((srcFmt == AV_PIX_FMT_YUV420P || srcFmt == AV_PIX_FMT_YUVJ420P) && src->width == w && src->height == h)
    {
        const int cw = (w + 1) / 2;
        const int ch = (h + 1) / 2;
        const size_t yBytes = static_cast<size_t>(w) * static_cast<size_t>(h);
        const size_t cBytes = static_cast<size_t>(cw) * static_cast<size_t>(ch);
        slot.pixels.resize(yBytes + 2u * cBytes);
        CopyPlane(slot.pixels.data(), src->data[0], w, h, src->linesize[0]);
        CopyPlane(slot.pixels.data() + yBytes, src->data[1], cw, ch, src->linesize[1]);
        CopyPlane(slot.pixels.data() + yBytes + cBytes, src->data[2], cw, ch, src->linesize[2]);
        slot.layout = kLayoutI420;
        slot.dxgi_format = kDxgiI420;
    }
    else
    {
        if (!c->sws || c->sws_w != src->width || c->sws_h != src->height || c->sws_fmt != srcFmt)
        {
            c->sws = sws_getCachedContext(
                c->sws,
                src->width, src->height, srcFmt,
                w, h, AV_PIX_FMT_BGRA,
                SWS_BILINEAR, nullptr, nullptr, nullptr);
            if (!c->sws)
            {
                SetErr("sws_getCachedContext failed");
                return false;
            }
            c->sws_w = src->width;
            c->sws_h = src->height;
            c->sws_fmt = srcFmt;
        }

        const size_t needed = static_cast<size_t>(w) * static_cast<size_t>(h) * 4u;
        slot.pixels.resize(needed);
        uint8_t* dstData[4] = { slot.pixels.data(), nullptr, nullptr, nullptr };
        int      dstLinesize[4] = { w * 4, 0, 0, 0 };
        sws_scale(c->sws, src->data, src->linesize, 0, src->height, dstData, dstLinesize);
        slot.layout = kLayoutBgra;
        slot.dxgi_format = kDxgiBgra;
    }

    c->cur_pts   = pts;
    c->has_frame = true;
    return true;
}

extern "C" {

VD_API VdDecoder* vd_create(void* /*d3d11_device*/, int /*gpu_index*/, unsigned /*flags*/)
{
    auto* d = new VdDecoder();
    InitHardwareDevice(d);
    return d;
}

VD_API void vd_destroy(VdDecoder* d)
{
    if (!d)
        return;
    std::vector<VdClip*> toClose;
    {
        std::lock_guard<std::mutex> lock(d->mtx);
        toClose.swap(d->clips);
    }
    for (VdClip* c : toClose)
    {
        FreeClipResources(c);
        delete c;
    }
    if (d->hw_dev)
        av_buffer_unref(&d->hw_dev);
    delete d;
}

VD_API void* vd_d3d11_device(VdDecoder* /*d*/) { return nullptr; }

VD_API const char* vd_gpu_name(VdDecoder* d)
{
    return d ? d->gpu_name.c_str() : "";
}

VD_API void* vd_shared_fence_handle(VdDecoder* /*d*/) { return nullptr; }
VD_API unsigned long long vd_adapter_luid(VdDecoder* /*d*/) { return 0; }
VD_API int vd_set_consumer_fence(VdDecoder* /*d*/, void* /*shared_fence_handle*/) { return 0; }
VD_API void vd_consumer_submitted(VdDecoder* /*d*/, unsigned long long /*fence_value*/) {}

VD_API VdClip* vd_open(VdDecoder* d, const char* path_utf8, VdClipInfo* info)
{
    if (!d || !path_utf8 || !*path_utf8)
    {
        SetErr("Invalid arguments to vd_open");
        return nullptr;
    }

    auto* c = new VdClip();
    c->owner = d;

    int rc = avformat_open_input(&c->fmt, path_utf8, nullptr, nullptr);
    if (rc < 0)
    {
        SetErr("avformat_open_input failed: " + AvErr(rc));
        FreeClipResources(c);
        delete c;
        return nullptr;
    }

    rc = avformat_find_stream_info(c->fmt, nullptr);
    if (rc < 0)
    {
        SetErr("avformat_find_stream_info failed: " + AvErr(rc));
        FreeClipResources(c);
        delete c;
        return nullptr;
    }

    const AVCodec* dec = nullptr;
    c->stream_idx = av_find_best_stream(c->fmt, AVMEDIA_TYPE_VIDEO, -1, -1, &dec, 0);
    if (c->stream_idx < 0 || !dec)
    {
        SetErr("No video stream found");
        FreeClipResources(c);
        delete c;
        return nullptr;
    }

    AVStream* st = c->fmt->streams[c->stream_idx];
    if (d->hw_dev && st->codecpar->codec_id == AV_CODEC_ID_AV1)
    {
        const AVCodec* nativeAv1 = avcodec_find_decoder_by_name("av1");
        if (nativeAv1)
            dec = nativeAv1;
    }

    c->time_base = st->time_base;
    c->start_ts  = (st->start_time != AV_NOPTS_VALUE) ? st->start_time : 0;
    c->dec       = dec;
    ReadKeyframeIndex(c, st);

    const AVCodecDescriptor* desc = avcodec_descriptor_get(dec->id);
    if (desc && (desc->props & AV_CODEC_PROP_INTRA_ONLY))
        c->all_intra = true;

    if (d->hw_dev)
    {
        c->codec = OpenCodec(c, true, false);
        c->hw_active = (c->codec != nullptr);
    }
    if (!c->codec)
        c->codec = OpenCodec(c, false, false);
    if (!c->codec)
    {
        SetErr("Could not open a decoder for the video stream");
        FreeClipResources(c);
        delete c;
        return nullptr;
    }
    if (!c->hw_active && c->all_intra)
        c->codec_fast = OpenCodec(c, false, true);

    c->frame   = av_frame_alloc();
    c->swframe = av_frame_alloc();
    c->pkt     = av_packet_alloc();
    if (!c->frame || !c->swframe || !c->pkt)
    {
        SetErr("Failed to allocate AVFrame/AVPacket");
        FreeClipResources(c);
        delete c;
        return nullptr;
    }

    c->width  = c->codec->width;
    c->height = c->codec->height;

    std::string nvWhy = "built without CUDA support";
#ifdef VD_HAVE_CUDA
    {
        const char* nvEnv = std::getenv("SPARKYEDIT_NVDEC_DIRECT"); // =0 keeps FFmpeg's hwaccel as the only decoder
        if (nvEnv && nvEnv[0] == '0')
            nvWhy = "switched off by SPARKYEDIT_NVDEC_DIRECT=0";
        else if (d->hw_type != AV_HWDEVICE_TYPE_CUDA)
            nvWhy = "no NVIDIA CUDA device in use (the decoder runs on another device or the CPU)";
        else if (!d->zc_ok)
            nvWhy = "zero-copy device output is not available on this decoder";
        else
        {
            std::string nvErr;
            c->nv = vdnv::Clip::Open(d->cu_ctx, path_utf8, nvErr);
            if (c->nv && c->nv->width() == c->width && c->nv->height() == c->height)
            {
                c->nv_active = true;
                nvWhy.clear();
                std::fprintf(stderr, "[VideoDecoder] NVDEC direct ACTIVE for this clip (no libavcodec in the decode loop): %s\n", path_utf8);
            }
            else
            {
                nvWhy = c->nv ? "picture size differs from the container's" : nvErr;
                std::fprintf(stderr, "[VideoDecoder] NVDEC direct not used for this clip: %s\n", nvWhy.c_str());
                c->nv.reset();
            }
        }
    }
#endif
    if (!c->nv_active && !c->hw_active)
        nvWhy += "; FFmpeg hardware decode is not available for this clip either, so it decodes on the CPU";
    UpdateKind(c, nvWhy.c_str());

    AVRational fr = av_guess_frame_rate(c->fmt, st, nullptr);
    c->fps = (fr.num > 0 && fr.den > 0) ? av_q2d(fr) : 30.0;
    if (c->fps <= 0.0 || !std::isfinite(c->fps))
        c->fps = 30.0;

    if (st->duration != AV_NOPTS_VALUE && st->duration > 0)
        c->duration = st->duration * av_q2d(st->time_base);
    else if (c->fmt->duration != AV_NOPTS_VALUE && c->fmt->duration > 0)
        c->duration = c->fmt->duration / static_cast<double>(AV_TIME_BASE);
    else
        c->duration = 0.0;

    AVRational sar = st->sample_aspect_ratio.num > 0 ? st->sample_aspect_ratio : c->codec->sample_aspect_ratio;
    double par = (sar.num > 0 && sar.den > 0) ? av_q2d(sar) : 1.0;
    c->display_aspect = (c->height > 0) ? (c->width * par) / static_cast<double>(c->height) : 1.0;

    if (info)
    {
        info->width       = c->width;
        info->height      = c->height;
        info->fps         = c->fps;
        info->duration    = c->duration;
        info->frame_count = static_cast<int>(std::llround(c->duration * c->fps));
        info->all_intra   = c->all_intra ? 1 : 0;
    }

    {
        std::lock_guard<std::mutex> lock(d->mtx);
        d->clips.push_back(c);
    }
    return c;
}

VD_API void vd_close(VdClip* c)
{
    if (!c)
        return;
    VdDecoder* d = c->owner;
    if (d)
    {
        std::lock_guard<std::mutex> lock(d->mtx);
        auto it = std::find(d->clips.begin(), d->clips.end(), c);
        if (it != d->clips.end())
            d->clips.erase(it);
    }
    FreeClipResources(c);
    delete c;
}


#ifdef VD_HAVE_CUDA
static void FillDevOutput(const VdClip* c, const VdDevSlot& s, VdDevFrame* out)
{
    std::memset(out, 0, sizeof(*out));
    out->pts            = s.pts;
    out->width          = c->dev_w;
    out->height         = c->dev_h;
    out->display_aspect = c->display_aspect;
    out->layout         = kLayoutNv12;
    out->dev_fd         = s.fd;
    out->dev_id         = s.id;
    out->dev_alloc      = c->dev_alloc;
    out->dev_bytes      = c->dev_bytes;
    out->pitch          = static_cast<unsigned>(c->dev_pitch);
    out->uv_offset      = static_cast<unsigned>(c->dev_uv_off);
    out->pic_id         = s.pic_id;
}
#endif

// The current picture goes to the caller. Host request (out): downloads it first when it only exists on the device. Device request (dev): 1 = it only exists in host memory.
static int ServeCurrent(VdClip* c, VdFrame* out, VdDevFrame* dev)
{
#ifdef VD_HAVE_CUDA
    if (dev)
    {
        if (c->cur_dev < 0)
            return 1;
        FillDevOutput(c, c->devring[c->cur_dev], dev);
        return 0;
    }
    if (!c->cur_host_valid && c->cur_dev >= 0)
    {
        c->cur_slot = (c->cur_slot + 1) % VD_FRAME_RING;
        if (!DownloadDevice(c, c->cur_dev, c->ring[c->cur_slot]))
        {
            SetErr("could not download the device picture");
            return -1;
        }
        c->cur_host_valid = true;
    }
#else
    if (dev)
        return 1;
#endif
    FillOutput(c, c->ring[c->cur_slot], out);
    return 0;
}

#ifdef VD_HAVE_CUDA
// Direct NVDEC path: the picture is decoded by NvdecDirect (no libavcodec) and written straight into a device ring slot. Returns -2 when the path failed and was
// switched off for this clip: the caller continues with the FFmpeg path for the same request.
static int GetFrameNv(VdClip* c, double seconds, double frameDur, VdFrame* out, VdDevFrame* dev)
{
    auto disable = [&](const char* whyIn) {
        const std::string why = whyIn ? whyIn : "unknown"; // a copy: whyIn can point into c->nv (its error text), which is freed below
        std::fprintf(stderr, "[VideoDecoder] NVDEC direct stopped (%s), continuing with FFmpeg\n", why.c_str());
        c->nv_active = false;
        c->nv.reset();
        c->has_frame = false;
        c->cur_dev = -1;
        c->cur_host_valid = true;
        UpdateKind(c, (std::string("NVDEC direct stopped during playback: ") + why).c_str());
        return -2;
    };

    const int rank = c->nv->rankFor(seconds, frameDur * 0.25);
    if (c->has_frame && c->cur_rank == rank)
        return ServeCurrent(c, out, dev);
    if (!EnsureDevRing(c, c->width, c->height))
        return disable("device buffers");

    const int idx = c->dev_next;
    VdDevSlot& s = c->devring[idx];
    if (!c->nv->decode(rank, static_cast<uint64_t>(s.ptr), c->dev_pitch, c->dev_uv_off))
        return disable(c->nv->error().c_str());

    c->dev_next = (idx + 1) % kDevRing;
    s.pts = c->nv->ptsOf(rank);
    s.pic_id = c->owner->next_id++;
    c->cur_dev = idx;
    c->cur_host_valid = false;
    c->cur_pts = s.pts;
    c->cur_rank = rank;
    c->has_frame = true;
    return ServeCurrent(c, out, dev);
}
#endif

static int GetFrameLocked(VdClip* c, double seconds, VdFrame* out, VdDevFrame* dev)
{
    const double frameDur = c->fps > 0.0 ? (1.0 / c->fps) : (1.0 / 30.0);
    if (c->duration > 0.0)
    {
        const double last = std::max(0.0, c->duration - frameDur);
        seconds = std::clamp(seconds, 0.0, last);
    }
    else if (seconds < 0.0)
    {
        seconds = 0.0;
    }

    const double tol = frameDur * 0.5;
    if (c->has_frame && std::abs(seconds - c->cur_pts) < tol)
        return ServeCurrent(c, out, dev);

#ifdef VD_HAVE_CUDA
    if (c->nv_active)
    {
        const int nvr = GetFrameNv(c, seconds, frameDur, out, dev);
        if (nvr != -2)
            return nvr;
    }
#endif

    bool needSeek;
    if (!c->has_frame || seconds < c->cur_pts - frameDur * 0.25)
        needSeek = true;
    else if (seconds <= c->cur_pts + frameDur * 1.5)
        needSeek = false;
    else if (c->all_intra)
        needSeek = true;
    else
    {
        const double key = KeyframeBefore(c, seconds + frameDur * 0.25);
        needSeek = (key >= 0.0) ? (key > c->cur_pts + frameDur * 0.5) : (seconds > c->cur_pts + 2.0);
    }

    AVCodecContext* cx = (needSeek && c->codec_fast) ? c->codec_fast : c->codec;
    if (c->active != cx)
    {
        avcodec_flush_buffers(cx);
        c->active = cx;
    }

    if (needSeek)
    {
        AVStream* st = c->fmt->streams[c->stream_idx];
        double seekPoint;
        if (c->all_intra)
        {
            seekPoint = seconds + 0.45 * frameDur;
        }
        else
        {
            const int delay = std::max(st->codecpar->video_delay, cx->has_b_frames);
            const int margin = std::clamp(delay + 2, 2, 8);
            seekPoint = std::max(0.0, seconds - margin * frameDur);
        }
        int64_t targetTs = static_cast<int64_t>(std::llround(seekPoint / av_q2d(c->time_base))) + c->start_ts;
        if (targetTs < c->start_ts)
            targetTs = c->start_ts;
        av_seek_frame(c->fmt, c->stream_idx, targetTs, AVSEEK_FLAG_BACKWARD);
        avcodec_flush_buffers(cx);
        c->has_frame = false;
        c->cur_dev = -1;
        c->cur_host_valid = true;
    }

    AVFrame* bestFrame = av_frame_alloc();
    if (!bestFrame)
    {
        SetErr("av_frame_alloc failed");
        return -1;
    }
    bool   haveBest = false;
    double bestPts  = 0.0;

    auto acceptFrame = [&](AVFrame* f) -> bool {
        const double pts = FramePtsSeconds(c, f);
        if (!haveBest || pts <= seconds + frameDur * 0.25)
        {
            av_frame_unref(bestFrame);
            av_frame_move_ref(bestFrame, f);
            bestPts  = pts;
            haveBest = true;
        }
        return pts >= seconds - frameDur * 0.25;
    };

    bool done = false;
    bool eofSent = false;
    while (!done)
    {
        int rc = avcodec_receive_frame(cx, c->frame);
        if (rc == 0)
        {
            if (acceptFrame(c->frame))
                done = true;
            continue;
        }
        if (rc == AVERROR_EOF)
            break;
        if (rc != AVERROR(EAGAIN))
        {
            SetErr("avcodec_receive_frame failed: " + AvErr(rc));
            av_frame_free(&bestFrame);
            return -1;
        }

        if (eofSent)
            break;

        while (true)
        {
            int prc = av_read_frame(c->fmt, c->pkt);
            if (prc == AVERROR_EOF)
            {
                avcodec_send_packet(cx, nullptr);
                eofSent = true;
                break;
            }
            if (prc < 0)
            {
                SetErr("av_read_frame failed: " + AvErr(prc));
                av_frame_free(&bestFrame);
                return -1;
            }
            if (c->pkt->stream_index == c->stream_idx)
            {
                int src = avcodec_send_packet(cx, c->pkt);
                av_packet_unref(c->pkt);
                if (src < 0 && src != AVERROR(EAGAIN))
                {
                    SetErr("avcodec_send_packet failed: " + AvErr(src));
                    av_frame_free(&bestFrame);
                    return -1;
                }
                break;
            }
            av_packet_unref(c->pkt);
        }
    }

    bool ok = false;
    int  result = 0;
    if (haveBest)
    {
        AVFrame* src = bestFrame;
#ifdef VD_HAVE_CUDA
        if (dev && c->hw_active && c->owner->zc_ok && c->owner->hw_type == AV_HWDEVICE_TYPE_CUDA
            && bestFrame->format == static_cast<int>(c->hw_pix_fmt) && bestFrame->hw_frames_ctx)
        {
            const AVHWFramesContext* fc = reinterpret_cast<const AVHWFramesContext*>(bestFrame->hw_frames_ctx->data);
            const int w = c->width > 0 ? c->width : bestFrame->width;
            const int h = c->height > 0 ? c->height : bestFrame->height;
            if (fc->sw_format == AV_PIX_FMT_NV12 && bestFrame->width == w && bestFrame->height == h)
            {
                const int idx = StoreDevice(c, bestFrame, bestPts, w, h);
                if (idx >= 0)
                {
                    c->cur_dev = idx;
                    c->cur_host_valid = false;
                    c->cur_pts = bestPts;
                    c->has_frame = true;
                    FillDevOutput(c, c->devring[idx], dev);
                    av_frame_free(&bestFrame);
                    return 0;
                }
            }
        }
#endif
        if (c->hw_active && bestFrame->format == static_cast<int>(c->hw_pix_fmt))
        {
            av_frame_unref(c->swframe);
            int trc = av_hwframe_transfer_data(c->swframe, bestFrame, 0);
            if (trc >= 0)
                trc = av_frame_copy_props(c->swframe, bestFrame);
            if (trc < 0)
            {
                SetErr("av_hwframe_transfer_data failed: " + AvErr(trc));
                av_frame_free(&bestFrame);
                return -1;
            }
            src = c->swframe;
        }
        ok = StoreFrame(c, src, bestPts);
        if (ok)
        {
            c->cur_dev = -1;
            c->cur_host_valid = true;
            if (dev)
                result = 1; // decoded, but only in host memory: the caller takes it from vd_get_frame (no new decode)
            else
                FillOutput(c, c->ring[c->cur_slot], out);
        }
    }
    else if (c->has_frame)
    {
        result = ServeCurrent(c, out, dev);
        ok = result >= 0;
    }
    else
    {
        SetErr("No video frame decoded at requested time");
    }

    av_frame_free(&bestFrame);
    return ok ? result : -1;
}

VD_API int vd_get_frame(VdDecoder* d, VdClip* c, double seconds, VdFrame* out)
{
    if (!d || !c || !out)
    {
        SetErr("Invalid arguments to vd_get_frame");
        return -1;
    }

    c->last_use_ms.store(NowMs());
    std::lock_guard<std::mutex> lock(d->mtx);

    int rc = GetFrameLocked(c, seconds, out, nullptr);
    if (rc != 0 && c->hw_active && SwitchToSoftware(c))
        rc = GetFrameLocked(c, seconds, out, nullptr);
    return rc;
}

// Zero-copy variant: 0 = *out describes a CUDA allocation holding the NV12 picture (import it, never close the fd); 1 = not available as a device picture
// (software decode, 10 bit, zero-copy off): call vd_get_frame for the same time (no second decode); -1 = failure.
VD_API int vd_get_frame_dev(VdDecoder* d, VdClip* c, double seconds, VdDevFrame* out)
{
    if (!d || !c || !out)
    {
        SetErr("Invalid arguments to vd_get_frame_dev");
        return -1;
    }
#ifdef VD_HAVE_CUDA
    c->last_use_ms.store(NowMs());
    if (!d->zc_ok)
        return 1;
    std::lock_guard<std::mutex> lock(d->mtx);
    int rc = GetFrameLocked(c, seconds, nullptr, out);
    if (rc < 0 && c->hw_active && SwitchToSoftware(c))
        rc = GetFrameLocked(c, seconds, nullptr, out);
    return rc;
#else
    return 1;
#endif
}

// LIVE decoder of one clip, no decoder lock: returns VD_DEC_* (what this clip decodes with RIGHT NOW, computed from the real state, not from what was intended). `reason` (may be
// NULL) receives why the clip is not on NVDEC direct (empty when it is). `idle_ms` (may be NULL) = ms since the last picture was requested from this clip, -1 = never.
VD_API int vd_clip_decoder(VdClip* c, char* reason, int reason_len, int* idle_ms)
{
    if (!c)
        return VD_DEC_UNKNOWN;
    if (reason && reason_len > 0)
    {
        std::lock_guard<std::mutex> lk(c->reason_mtx);
        std::snprintf(reason, static_cast<size_t>(reason_len), "%s", c->dec_reason.c_str());
    }
    if (idle_ms)
    {
        long long t = c->last_use_ms.load();
        *idle_ms = t == 0 ? -1 : static_cast<int>(std::min<long long>(NowMs() - t, 2000000000LL));
    }
    return c->dec_kind.load();
}

// UUID of the GPU the decoder runs on (16 bytes), to compare with the renderer's Vulkan device. 0 = written, -1 = no zero-copy on this decoder.
VD_API int vd_device_uuid(VdDecoder* d, unsigned char* uuid_out)
{
#ifdef VD_HAVE_CUDA
    if (!d || !d->zc_ok || !uuid_out)
        return -1;
    std::memcpy(uuid_out, d->uuid, 16);
    return 0;
#else
    (void)d; (void)uuid_out;
    return -1;
#endif
}

VD_API void* vd_texture_create(VdDecoder* /*d*/, int /*width*/, int /*height*/, int /*levels*/, const void* const* /*pixels*/, const int* /*row_pitches*/)
{
    SetErr("Use SR_TextureCreate on Linux Vulkan");
    return nullptr;
}

VD_API void vd_texture_release(void* /*texture*/) {}

VD_API int vd_read_luma(VdDecoder* d, VdClip* c, double seconds, int x, int y, int w, int h, unsigned char* dst, int dst_pitch, double* pts_out)
{
    if (!d || !c || !dst || w <= 0 || h <= 0 || dst_pitch < w)
    {
        SetErr("Invalid arguments to vd_read_luma");
        return -1;
    }

    VdFrame frame{};
    if (vd_get_frame(d, c, seconds, &frame) != 0)
        return -1;

    if (pts_out)
        *pts_out = frame.pts;

    const uint8_t* src = static_cast<const uint8_t*>(frame.rgb_texture);
    const int fw = frame.width;
    const int fh = frame.height;
    if (!src || fw <= 0 || fh <= 0)
        return -1;

    if (frame.yuv_format == kLayoutNv12 || frame.yuv_format == kLayoutI420)
    {
        for (int row = 0; row < h; ++row)
        {
            const int sy = std::clamp(y + row, 0, fh - 1);
            const uint8_t* srcRow = src + static_cast<size_t>(sy) * static_cast<size_t>(fw);
            uint8_t* dstRow = dst + static_cast<size_t>(row) * static_cast<size_t>(dst_pitch);
            if (x >= 0 && x + w <= fw)
            {
                std::memcpy(dstRow, srcRow + x, static_cast<size_t>(w));
            }
            else
            {
                for (int col = 0; col < w; ++col)
                    dstRow[col] = srcRow[std::clamp(x + col, 0, fw - 1)];
            }
        }
        return 0;
    }

    for (int row = 0; row < h; ++row)
    {
        const int sy = std::clamp(y + row, 0, fh - 1);
        const uint8_t* srcRow = src + static_cast<size_t>(sy) * static_cast<size_t>(fw) * 4u;
        uint8_t* dstRow = dst + static_cast<size_t>(row) * static_cast<size_t>(dst_pitch);
        for (int col = 0; col < w; ++col)
        {
            const int sx = std::clamp(x + col, 0, fw - 1);
            const uint8_t* px = srcRow + static_cast<size_t>(sx) * 4u;
            const float b = px[0];
            const float g = px[1];
            const float r = px[2];
            dstRow[col] = static_cast<uint8_t>(std::clamp(static_cast<int>(0.2126f * r + 0.7152f * g + 0.0722f * b + 0.5f), 0, 255));
        }
    }
    return 0;
}

VD_API const char* vd_last_error(void)
{
    return g_vdLastError.c_str();
}

} // extern "C"
