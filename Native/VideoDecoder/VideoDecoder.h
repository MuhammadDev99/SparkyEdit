// VideoDecoder.h - C API of VideoDecoder.dll
//
// Decodes video on the GPU (FFmpeg + D3D11VA) and hands the decoded pictures to YOUR renderer (Diligent).
// It never creates a window or a swap chain and never presents anything. Pictures stay on the GPU the whole way:
// no readback, no upload, no CPU copy.
//
// The host says WHICH picture it wants (a time in the file); the DLL decodes exactly that frame and returns it
// as a VdFrame. No audio, no clock, no threads of its own.
//
//   VdDecoder *d = vd_create(NULL, 0, VD_CONVERT_RGB);       // or pass Diligent's ID3D11Device (see below)
//   VdClipInfo info;
//   VdClip    *c = vd_open(d, "C:\\clips\\a.mp4", &info);
//   VdFrame    f;
//   vd_get_frame(d, c, 12.345, &f);                           // f.rgb_texture is the picture at 12.345 s
//   ...draw f.rgb_texture on your quad...
//   vd_close(c);
//   vd_destroy(d);
//
// OUTPUT FORMS (both are always described in VdFrame; which are filled depends on the flags of vd_create)
//
//   RGB texture  (VD_CONVERT_RGB, default)
//       An ID3D11Texture2D in B8G8R8A8_UNORM (8-bit video) or R10G10B10A2_UNORM (10-bit video), already converted from
//       YUV by one small GPU pass inside the DLL (the pass runs on a deferred context and restores the immediate
//       context's state, so it cannot disturb Diligent's cached state). This is what Diligent can wrap directly
//       (IRenderDeviceD3D11::CreateTexture2DFromD3DResource, or for D3D12 OpenSharedHandle - see VD_SHARED_OUTPUT).
//
//   Raw YUV      (always filled)
//       The decoder's own NV12/P010 texture array + slice, plus ready-made plane SRVs and the YUV->RGB matrix
//       (VdFrameColor), for a host that wants to do the conversion in its own shader. Zero extra GPU work.
//
// DEVICE SHARING
//   vd_create(NULL, gpu, flags)       the DLL creates the D3D11 device (with VIDEO_SUPPORT). Get it with
//                                     vd_d3d11_device() and let Diligent attach to it
//                                     (IEngineFactoryD3D11::AttachToD3D11Device) - then everything is one device.
//   vd_create(pDevice, 0, flags)      use the host's ID3D11Device. It MUST have been created with
//                                     D3D11_CREATE_DEVICE_VIDEO_SUPPORT (and BGRA_SUPPORT). The DLL AddRef()s it.
//   VD_SHARED_OUTPUT                  the RGB textures are created shareable (NT handle) and a shared fence is signalled
//                                     after each picture: use this when the renderer is on D3D12 or another device.
//
// D3D12 RENDERER (zero copy across APIs, same GPU) - the protocol, both directions:
//   1. vd_create(NULL, gpu, VD_SHARED_OUTPUT). Give the renderer vd_adapter_luid() (it must use the same adapter) and
//      vd_shared_fence_handle().
//   2. Producer -> consumer: per picture the renderer opens rgb_shared_handle (cache it by rgb_id, NOT by the handle value: a closed
//      handle number can be reused) and makes its queue Wait(fence, fence_value) before it reads the texture.
//   3. Consumer -> producer: the renderer creates a SHARED fence of its own, hands its NT handle to vd_set_consumer_fence(), and
//      signals it (increasing values) on its queue after every frame that read pictures. After submitting such a frame the host calls
//      vd_consumer_submitted(value). Before the decoder overwrites a ring slot that may still be read it waits on that fence (GPU side, never
//      blocks the CPU). Without step 3 the decoder would overwrite a picture the renderer is still sampling.
//
// LIFETIME OF A FRAME
//   Every pointer in a VdFrame is BORROWED from the DLL. A frame stays valid until VD_FRAME_RING (4) newer pictures
//   have been produced on the same clip, or until vd_close(clip). Asking again for the picture you already have
//   returns the same textures without decoding. Never Release() anything in a VdFrame.
//
// THREADING
//   Every call is serialized inside the DLL, so any thread may call, one at a time. The decode itself runs on the
//   calling thread. A VdClip belongs to the VdDecoder that opened it (they share one GPU device).
//   vd_destroy() closes every clip that is still open: after it, do not use or vd_close() those clips.
#ifndef VIDEODECODER_H
#define VIDEODECODER_H

#ifdef _WIN32
#  ifdef VIDEODECODER_EXPORTS
#    define VD_API __declspec(dllexport)
#  else
#    define VD_API __declspec(dllimport)
#  endif
#else
#  define VD_API __attribute__((visibility("default")))
#endif

#ifdef __cplusplus
extern "C" {
#endif

typedef struct VdDecoder VdDecoder;
typedef struct VdClip    VdClip;

enum {
    VD_CONVERT_RGB    = 1,   // also produce a ready-to-sample RGB texture per picture
    VD_SHARED_OUTPUT  = 2    // RGB textures get NT shared handles + a shared fence (implies VD_CONVERT_RGB)
};

enum { VD_FRAME_RING = 4 };

enum { VD_YUV_NV12 = 0, VD_YUV_P010 = 1 };

typedef struct VdClipInfo {
    int    width;        // pixels
    int    height;
    double fps;          // frames per second
    double duration;     // seconds
    int    frame_count;  // about duration * fps
    int    all_intra;    // 1: every frame is a keyframe (fastest seeking: one decode per picture)
} VdClipInfo;

// YUV -> RGB constants. Layout matches the cbuffer of the reference pixel shader in README.md (7 x float4):
//   float3 s = float3(Y, U, V) * off.w - off.xyz;
//   rgb      = saturate(float3(dot(r0.xyz, s), dot(r1.xyz, s), dot(r2.xyz, s)));
// uv_scale: visible size / texture size (decoder textures are padded), multiply your 0..1 uv by it.
// uv_max_luma / uv_max_chroma: clamp for the sampled uv (keeps bilinear taps out of the padding).
typedef struct VdFrameColor {
    float r0[4], r1[4], r2[4];
    float off[4];
    float uv_scale[4];
    float uv_max_luma[4];
    float uv_max_chroma[4];
} VdFrameColor;

typedef struct VdFrame {
    double pts;                       // time of this picture in the file (seconds)
    int    width, height;             // visible size in pixels
    double display_aspect;            // display width / height (includes the pixel aspect ratio)

    // ---- converted picture (NULL unless VD_CONVERT_RGB)
    void  *rgb_texture;               // ID3D11Texture2D*  (RENDER_TARGET | SHADER_RESOURCE, width x height)
    int    rgb_dxgi_format;           // DXGI_FORMAT of rgb_texture
    void  *rgb_shared_handle;         // HANDLE (NT) for OpenSharedHandle; NULL unless VD_SHARED_OUTPUT. Do not CloseHandle.

    // ---- cross-device synchronisation (VD_SHARED_OUTPUT only)
    // Make your queue wait for this value on the fence from vd_shared_fence_handle() before reading rgb_texture.
    unsigned long long fence_value;
    // Identifies this texture for as long as it lives (a new texture, e.g. after a resolution change, gets a new id). VD_SHARED_OUTPUT hosts
    // key their imported-texture cache on it. 0 when there is no RGB texture.
    unsigned long long rgb_id;

    // ---- raw decoder output (always filled)
    int    yuv_format;                // VD_YUV_NV12 / VD_YUV_P010
    void  *yuv_texture;               // ID3D11Texture2D* (texture ARRAY, decoder-owned)
    unsigned yuv_slice;               // array slice that holds this picture
    unsigned yuv_tex_width, yuv_tex_height;   // padded size of yuv_texture
    void  *yuv_srv_luma;              // ID3D11ShaderResourceView*  (R8 / R16, this slice)
    void  *yuv_srv_chroma;            // ID3D11ShaderResourceView*  (R8G8 / R16G16, this slice)
    VdFrameColor color;
} VdFrame;

// Creates the decoder. d3d11_device: NULL = create our own device on GPU `gpu_index` (0 = first hardware GPU);
// otherwise the host's ID3D11Device* (gpu_index is ignored). Returns NULL on failure; vd_last_error() says why.
VD_API VdDecoder  *vd_create(void *d3d11_device, int gpu_index, unsigned flags);
VD_API void        vd_destroy(VdDecoder *d);

// The ID3D11Device* in use (not AddRef'd; valid until vd_destroy). Lets Diligent attach to the DLL's device.
VD_API void       *vd_d3d11_device(VdDecoder *d);

// Name of the GPU in use (UTF-8, valid until vd_destroy).
VD_API const char *vd_gpu_name(VdDecoder *d);

// HANDLE (NT) of the shared fence (an ID3D11Fence / ID3D12Fence once opened), or NULL without VD_SHARED_OUTPUT.
VD_API void       *vd_shared_fence_handle(VdDecoder *d);

// LUID of the adapter the decoder runs on: (HighPart << 32) | LowPart. A D3D12 renderer must be created on the same adapter.
VD_API unsigned long long vd_adapter_luid(VdDecoder *d);

// Consumer -> producer synchronisation (VD_SHARED_OUTPUT). `shared_fence_handle` is the NT handle of a fence the RENDERER created with
// D3D12_FENCE_FLAG_SHARED. Returns 0 on success, -1 on failure (vd_last_error()). The handle is only used during the call.
VD_API int         vd_set_consumer_fence(VdDecoder *d, void *shared_fence_handle);

// The host has submitted a frame that reads pictures and will signal the consumer fence with `fence_value` when the GPU is done with it.
// Lock free: safe from the UI thread while another thread is decoding. Call it right after the frame was submitted.
VD_API void        vd_consumer_submitted(VdDecoder *d, unsigned long long fence_value);

// Opens a video file (UTF-8 path). Returns NULL on failure; vd_last_error() says why.
VD_API VdClip     *vd_open(VdDecoder *d, const char *path_utf8, VdClipInfo *info);
VD_API void        vd_close(VdClip *c);

// Decodes the picture shown at `seconds` (source time; clamped to the clip) and fills *out. Frame accurate:
// the picture at or just before `seconds`. Asking for the same picture again returns it without decoding.
// Returns 0 on success, -1 on failure (vd_last_error()); *out is untouched on failure.
VD_API int         vd_get_frame(VdDecoder *d, VdClip *c, double seconds, VdFrame *out);

// STILL IMAGES: creates a GPU texture on the decoder's device from CPU pixels. Format B8G8R8A8_UNORM, DEFAULT usage,
// RENDER_TARGET | SHADER_RESOURCE (the same as the RGB pictures of vd_get_frame, so a renderer treats it like any frame).
// `levels` mip levels (1 = none): pixels[i] / row_pitches[i] describe level i (level 0 is width x height, every next level is
// max(1, w/2) x max(1, h/2)). The pixels are copied; the caller keeps its memory. Fails above the GPU's maximum texture size (16384).
// Takes NO decoder lock and uses NO device context (the device is multithread protected), so it may run on any thread while another
// thread decodes or draws. `d` must stay alive (no vd_destroy) during the call.
// Returns an ID3D11Texture2D* the CALLER owns (free it with vd_texture_release), or NULL on failure (vd_last_error()).
VD_API void       *vd_texture_create(VdDecoder *d, int width, int height, int levels, const void *const *pixels, const int *row_pitches);
VD_API void        vd_texture_release(void *texture);

// LUMA WINDOW (tracking, analysis): decodes the picture at `seconds` exactly like vd_get_frame and copies a w x h window of its LUMA (brightness) plane,
// top left at picture pixel (x, y), as 8-bit gray into `dst` (`dst_pitch` bytes per row, at least w). The window may reach outside the picture: the border
// pixels repeat. Only the window travels from the GPU to the CPU (a small shader pass + a staging copy of w x h bytes), never the picture: a 150 x 150
// window costs about the same as a 1 x 1 one. `pts_out` (may be NULL) gets the time of the picture. w and h: 1..2048.
// Needs no flags: use a decoder of its own (vd_create(NULL, 0, 0)) for analysis, so it never shares a device context with the viewer.
// Returns 0 on success, -1 on failure (vd_last_error()).
VD_API int         vd_read_luma(VdDecoder *d, VdClip *c, double seconds, int x, int y, int w, int h, unsigned char *dst, int dst_pitch, double *pts_out);


#if !defined(_WIN32)
// ZERO-COPY OUTPUT (Linux, NVIDIA CUDA hwaccel only). The decoded NV12 picture stays in VRAM, in a CUDA allocation the renderer imports into Vulkan through an fd.
// Layout: Y plane (height rows) at byte 0, interleaved UV plane ((height+1)/2 rows) at uv_offset, rows `pitch` bytes apart. The fd belongs to the decoder (dup() it,
// never close it); an allocation is reused for later pictures, so key an import cache on dev_id and re-copy whenever pic_id changes. A picture stays valid until the clip
// produced 6 newer device pictures.
typedef struct VdDevFrame {
    double pts;
    int    width, height;
    double display_aspect;
    int    layout;                    // 1 = NV12
    int    dev_fd;
    unsigned long long dev_id;        // identifies the allocation
    unsigned long long dev_alloc;     // size of the allocation in bytes
    unsigned long long dev_bytes;     // bytes of the picture (<= dev_alloc)
    unsigned           pitch;
    unsigned           uv_offset;
    unsigned long long pic_id;        // changes with every picture written into the allocation
} VdDevFrame;

// 0 = *out filled; 1 = no device picture possible (use vd_get_frame for the same time, it will not decode again); -1 = failure (vd_last_error()).
VD_API int vd_get_frame_dev(VdDecoder *d, VdClip *c, double seconds, VdDevFrame *out);
// GPU UUID (16 bytes) of the decoder's device. 0 = written; -1 = no zero-copy.
VD_API int vd_device_uuid(VdDecoder *d, unsigned char *uuid_out);
#endif

#if !defined(_WIN32)
// DECODER OF ONE CLIP (Linux). What a clip decodes with right now, computed from its real state at every change (open, NVDEC direct stopped, hardware -> CPU), readable from any thread
// without the decoder lock. Several clips can be open at once (stacked layers) and each one is on its own path.
#define VD_DEC_UNKNOWN       0
#define VD_DEC_NVDEC_DIRECT  1   // the direct NVDEC decoder (NvdecDirect.cpp), no libavcodec in the decode loop
#define VD_DEC_FFMPEG_CUDA   2   // FFmpeg's CUDA hwaccel (NVDEC through libavcodec)
#define VD_DEC_FFMPEG_VAAPI  3   // FFmpeg VAAPI (AMD / Intel)
#define VD_DEC_CPU           4   // software decode
// Returns VD_DEC_*. `reason`: why the clip is NOT on NVDEC direct (empty when it is). `idle_ms`: ms since a picture was last requested from this clip (-1 = never).
VD_API int vd_clip_decoder(VdClip *c, char *reason, int reason_len, int *idle_ms);
#endif

// Text of the last error on the calling thread (UTF-8). Valid until the next failing call on that thread.
VD_API const char *vd_last_error(void);

#ifdef __cplusplus
}
#endif
#endif
