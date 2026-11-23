// VideoDecoder.cpp - GPU video decode (FFmpeg D3D11VA) that hands decoded pictures to the host's renderer.
// No window, no swap chain, no presenting. Decoded frames live in the decoder's GPU textures; the optional
// YUV->RGB pass writes into DLL-owned GPU textures. Nothing ever touches the CPU.
// See VideoDecoder.h for the API.

#define WIN32_LEAN_AND_MEAN
#define NOMINMAX
#include <windows.h>
#include <d3d11.h>
#include <d3d11_4.h>
#include <dxgi1_2.h>
#include <d3dcompiler.h>
#include <wrl/client.h>

extern "C" {
#include <libavformat/avformat.h>
#include <libavcodec/avcodec.h>
#include <libavutil/avutil.h>
#include <libavutil/error.h>
#include <libavutil/hwcontext.h>
#include <libavutil/hwcontext_d3d11va.h>
}

#include <algorithm>
#include <cmath>
#include <cstdint>
#include <cstdio>
#include <cstring>
#include <memory>
#include <atomic>
#include <mutex>
#include <stdexcept>
#include <string>
#include <vector>

#ifndef VIDEODECODER_EXPORTS
#define VIDEODECODER_EXPORTS
#endif
#include "VideoDecoder.h"

#pragma comment(lib, "d3d11.lib")
#pragma comment(lib, "dxgi.lib")
#pragma comment(lib, "d3dcompiler.lib")
#pragma comment(lib, "avformat.lib")
#pragma comment(lib, "avcodec.lib")
#pragma comment(lib, "avutil.lib")

using Microsoft::WRL::ComPtr;

// ---------------------------------------------------------------- errors

static thread_local std::string g_error;

static void CheckHr(HRESULT hr, const char *what)
{
    if (FAILED(hr)) {
        char b[256];
        snprintf(b, sizeof b, "%s failed (HRESULT 0x%08X)", what, (unsigned)hr);
        throw std::runtime_error(b);
    }
}

static void CheckAv(int r, const char *what)
{
    if (r < 0) {
        char e[AV_ERROR_MAX_STRING_SIZE] = "";
        av_strerror(r, e, sizeof e);
        throw std::runtime_error(std::string(what) + " failed: " + e);
    }
}

// ---------------------------------------------------------------- shaders / colour

// Converts one decoded picture to RGB. Fullscreen triangle, viewport = picture size.
static const char *kShaderSrc = R"HLSL(
Texture2D    texY : register(t0);   // luma plane   (R8 / R16)
Texture2D    texC : register(t1);   // chroma plane (R8G8 / R16G16), interleaved U,V
SamplerState smp  : register(s0);

cbuffer Params : register(b0)
{
    float4 r0;        // rows of the YUV->RGB matrix (range scaling folded in)
    float4 r1;
    float4 r2;
    float4 off;       // xyz: offsets to subtract, w: sample scale (P010 keeps 10 bits in the top of 16)
    float4 uvScale;   // xy: visible size / texture size (decoder textures are padded)
    float4 uvMaxL;    // xy: clamp for luma, keeps bilinear taps out of the padding
    float4 uvMaxC;    // xy: clamp for chroma
};

struct VSOut { float4 pos : SV_Position; float2 uv : TEXCOORD0; };

VSOut VSMain(uint id : SV_VertexID)
{
    float2 t = float2((id << 1) & 2, id & 2);
    VSOut o;
    o.uv  = t;
    o.pos = float4(t * float2(2.0, -2.0) + float2(-1.0, 1.0), 0.0, 1.0);
    return o;
}

float4 PSMain(VSOut i) : SV_Target
{
    float2 t = i.uv * uvScale.xy;
    float  y = texY.Sample(smp, min(t, uvMaxL.xy)).r;
    float2 c = texC.Sample(smp, min(t, uvMaxC.xy)).rg;
    float3 s = float3(y, c) * off.w - off.xyz;
    return float4(saturate(float3(dot(r0.xyz, s), dot(r1.xyz, s), dot(r2.xyz, s))), 1.0);
}
)HLSL";

using Params = VdFrameColor;   // same 7 x float4 as the cbuffer above
static_assert(sizeof(Params) == 7 * 16, "VdFrameColor must match the shader cbuffer");

static void MakeParams(const AVFrame *f, bool deep, UINT texW, UINT texH, Params &p)
{
    double kr, kb;
    switch (f->colorspace) {
    case AVCOL_SPC_BT709:      kr = 0.2126; kb = 0.0722; break;
    case AVCOL_SPC_BT470BG:
    case AVCOL_SPC_SMPTE170M:  kr = 0.2990; kb = 0.1140; break;
    case AVCOL_SPC_SMPTE240M:  kr = 0.2120; kb = 0.0870; break;
    case AVCOL_SPC_BT2020_NCL:
    case AVCOL_SPC_BT2020_CL:  kr = 0.2627; kb = 0.0593; break;
    default:   // unspecified: HD -> BT.709, SD -> BT.601
        if (f->width > 1279 || f->height > 576) { kr = 0.2126; kb = 0.0722; }
        else                                    { kr = 0.2990; kb = 0.1140; }
    }
    const double kg = 1.0 - kr - kb;

    const bool full = (f->color_range == AVCOL_RANGE_JPEG);
    const int bits = deep ? 10 : 8;
    const double maxv = (double)((1 << bits) - 1);
    const double sh = (double)(1 << (bits - 8));
    const double coff = 128.0 * sh / maxv;
    double yoff = 0.0, ys = 1.0, cs = 1.0;
    if (!full) {
        yoff = 16.0 * sh / maxv;
        ys = maxv / (219.0 * sh);
        cs = maxv / (224.0 * sh);
    }
    const double k = deep ? 65535.0 / (maxv * 64.0) : 1.0;

    const double rows[3][3] = {
        { ys, 0.0,                              2.0 * (1.0 - kr) * cs },
        { ys, -2.0 * kb * (1.0 - kb) / kg * cs, -2.0 * kr * (1.0 - kr) / kg * cs },
        { ys, 2.0 * (1.0 - kb) * cs,            0.0 },
    };
    float *dst[3] = { p.r0, p.r1, p.r2 };
    for (int r = 0; r < 3; r++) {
        for (int c = 0; c < 3; c++) dst[r][c] = (float)rows[r][c];
        dst[r][3] = 0.f;
    }
    p.off[0] = (float)yoff; p.off[1] = (float)coff; p.off[2] = (float)coff; p.off[3] = (float)k;

    const double w = f->width, h = f->height, tw = texW, th = texH;
    p.uv_scale[0] = (float)(w / tw);          p.uv_scale[1] = (float)(h / th);
    p.uv_scale[2] = p.uv_scale[3] = 0.f;
    p.uv_max_luma[0] = (float)((w - 0.5) / tw);   p.uv_max_luma[1] = (float)((h - 0.5) / th);
    p.uv_max_luma[2] = p.uv_max_luma[3] = 0.f;
    p.uv_max_chroma[0] = (float)((w - 1.0) / tw);   p.uv_max_chroma[1] = (float)((h - 1.0) / th);
    p.uv_max_chroma[2] = p.uv_max_chroma[3] = 0.f;
}

static ComPtr<ID3DBlob> CompileShader(const char *entry, const char *target)
{
    ComPtr<ID3DBlob> code, err;
    HRESULT hr = D3DCompile(kShaderSrc, strlen(kShaderSrc), "VideoDecoder.hlsl", NULL, NULL, entry, target,
        D3DCOMPILE_OPTIMIZATION_LEVEL3, 0, code.GetAddressOf(), err.GetAddressOf());
    if (FAILED(hr)) {
        std::string msg = "Shader compile failed";
        if (err) msg += std::string(": ") + (const char *)err->GetBufferPointer();
        throw std::runtime_error(msg);
    }
    return code;
}

// Copies a window of the luma plane into a small R8 render target. Load (no filtering) with the coordinates clamped to the visible picture: a window that
// reaches outside repeats the border pixels. Same fullscreen triangle as the colour pass.
static const char *kLumaShaderSrc = R"HLSL(
Texture2D texY : register(t0);        // luma plane (R8 / R16): one slice of the decoder's texture array

cbuffer Window : register(b0)
{
    int4 win;       // xy: top left of the window in the picture
    int4 last;      // xy: last visible pixel (width - 1, height - 1)
};

struct VSOut { float4 pos : SV_Position; float2 uv : TEXCOORD0; };

VSOut VSMain(uint id : SV_VertexID)
{
    float2 t = float2((id << 1) & 2, id & 2);
    VSOut o;
    o.uv  = t;
    o.pos = float4(t * float2(2.0, -2.0) + float2(-1.0, 1.0), 0.0, 1.0);
    return o;
}

float4 PSMain(VSOut i) : SV_Target
{
    int2 p = clamp(win.xy + int2(i.pos.xy), int2(0, 0), last.xy);
    return float4(texY.Load(int3(p, 0)).r, 0.0, 0.0, 1.0);
}
)HLSL";

static ComPtr<ID3DBlob> CompileLumaShader(const char *entry, const char *target)
{
    ComPtr<ID3DBlob> code, err;
    HRESULT hr = D3DCompile(kLumaShaderSrc, strlen(kLumaShaderSrc), "VideoDecoderLuma.hlsl", NULL, NULL, entry, target,
        D3DCOMPILE_OPTIMIZATION_LEVEL3, 0, code.GetAddressOf(), err.GetAddressOf());
    if (FAILED(hr)) {
        std::string msg = "Luma shader compile failed";
        if (err) msg += std::string(": ") + (const char *)err->GetBufferPointer();
        throw std::runtime_error(msg);
    }
    return code;
}

// ---------------------------------------------------------------- views onto a decoder texture array

// The decoder's frames are slices of one texture array. A shader view per slice is created lazily and then reused.
struct TexViews {
    ComPtr<ID3D11Texture2D> tex;
    D3D11_TEXTURE2D_DESC desc = {};
    DXGI_FORMAT fy = DXGI_FORMAT_UNKNOWN, fc = DXGI_FORMAT_UNKNOWN;
    bool deep = false;
    std::vector<ComPtr<ID3D11ShaderResourceView>> y, c;

    // Makes views for `slice` of `t` available (y[slice], c[slice]).
    void Ensure(ID3D11Device *dev, ID3D11Texture2D *t, UINT slice)
    {
        if (t != tex.Get()) {
            D3D11_TEXTURE2D_DESC d;
            t->GetDesc(&d);
            if (d.Format == DXGI_FORMAT_NV12) {
                fy = DXGI_FORMAT_R8_UNORM;  fc = DXGI_FORMAT_R8G8_UNORM;   deep = false;
            } else if (d.Format == DXGI_FORMAT_P010) {
                fy = DXGI_FORMAT_R16_UNORM; fc = DXGI_FORMAT_R16G16_UNORM; deep = true;
            } else {
                throw std::runtime_error("Unsupported decoder surface format (only NV12 and P010 are handled).");
            }
            if (!(d.BindFlags & D3D11_BIND_SHADER_RESOURCE))
                throw std::runtime_error("Decoder textures were created without D3D11_BIND_SHADER_RESOURCE.");
            y.clear(); c.clear();
            y.resize(d.ArraySize); c.resize(d.ArraySize);
            tex = t;
            desc = d;
        }
        if (slice >= y.size()) throw std::runtime_error("Decoded frame has an invalid array index.");
        if (y[slice]) return;

        D3D11_SHADER_RESOURCE_VIEW_DESC v = {};
        v.ViewDimension = D3D11_SRV_DIMENSION_TEXTURE2DARRAY;
        v.Texture2DArray.MostDetailedMip = 0;
        v.Texture2DArray.MipLevels = 1;
        v.Texture2DArray.FirstArraySlice = slice;
        v.Texture2DArray.ArraySize = 1;
        v.Format = fy;
        CheckHr(dev->CreateShaderResourceView(tex.Get(), &v, y[slice].GetAddressOf()), "SRV(luma)");
        v.Format = fc;
        CheckHr(dev->CreateShaderResourceView(tex.Get(), &v, c[slice].GetAddressOf()), "SRV(chroma)");
    }
};

// One converted RGB picture (DLL-owned GPU texture).
struct RgbSlot {
    ComPtr<ID3D11Texture2D> tex;
    ComPtr<ID3D11RenderTargetView> rtv;
    HANDLE shared = NULL;                // NT handle, only with VD_SHARED_OUTPUT
    DXGI_FORMAT format = DXGI_FORMAT_UNKNOWN;
    UINT w = 0, h = 0;
    unsigned long long fenceValue = 0;   // fence value signalled after this slot was last written
    unsigned long long id = 0;           // unique per texture (changes when the texture is recreated), see VdFrame::rgb_id
    unsigned long long consumerStamp = 0; // VdDecoder::consumerCount when the slot was last written

    void Reset()
    {
        rtv.Reset();
        tex.Reset();
        if (shared) { CloseHandle(shared); shared = NULL; }
        w = h = 0;
        fenceValue = 0;
        id = 0;
    }
    ~RgbSlot() { Reset(); }
};

// ---------------------------------------------------------------- decoder (device + conversion pass)

struct VdClip;

struct VdDecoder {
    std::mutex mu;                       // every API call holds this
    unsigned flags = 0;
    bool convert = false, shared = false;
    std::string gpuName;

    ComPtr<ID3D11Device> dev;
    ComPtr<ID3D11DeviceContext> ctx;     // the immediate context (also used by FFmpeg for decoding)
    AVBufferRef *hwdev = NULL;           // FFmpeg's view of `dev`, shared by all clips

    // YUV -> RGB pass. Recorded on a deferred context and executed with RestoreContextState = TRUE, so the host's
    // immediate-context state (Diligent caches it!) is exactly as it was before the call.
    ComPtr<ID3D11DeviceContext> dctx;
    ComPtr<ID3D11VertexShader> vs;
    ComPtr<ID3D11PixelShader> ps;
    ComPtr<ID3D11SamplerState> smp;
    ComPtr<ID3D11RasterizerState> rs;
    ComPtr<ID3D11Buffer> cb;

    // Cross-device sync (VD_SHARED_OUTPUT)
    ComPtr<ID3D11Fence> fence;
    HANDLE fenceHandle = NULL;
    unsigned long long fenceValue = 0;

    // Consumer -> producer sync (the renderer's own shared fence, see vd_set_consumer_fence). The counters are atomics because
    // vd_consumer_submitted is called from the UI thread without taking `mu` (a decode can hold it for a while).
    ComPtr<ID3D11Fence> consumerFence;
    std::atomic<unsigned long long> consumerValue{0};   // highest value the host will signal on the consumer fence
    std::atomic<unsigned long long> consumerCount{0};   // how many frames the host has submitted so far
    std::atomic<unsigned long long> nextRgbId{1};
    unsigned long long luid = 0;

    std::vector<VdClip *> clips;

    // Luma window pass (vd_read_luma). Built on first use, so a decoder that never reads luma pays nothing.
    struct LumaPass {
        ComPtr<ID3D11DeviceContext> dctx;          // records the pass; executed with RestoreContextState like the colour pass
        ComPtr<ID3DBlob> vsBlob, psBlob;           // compiled once in Init (see there); ReadLuma only creates the shader objects from them
        ComPtr<ID3D11VertexShader> vs;
        ComPtr<ID3D11PixelShader> ps;
        ComPtr<ID3D11RasterizerState> rs;
        ComPtr<ID3D11Buffer> cb;
        ComPtr<ID3D11Texture2D> rt, staging;       // R8, capW x capH (grow only)
        ComPtr<ID3D11RenderTargetView> rtv;
        UINT capW = 0, capH = 0;
    } luma;

    void ReadLuma(const VdFrame &f, int x, int y, int w, int h, unsigned char *dst, int dstPitch);   // throws

    void Init(void *externalDevice, int gpuIndex, unsigned flagBits);   // throws; the destructor cleans up a half-built decoder
    ~VdDecoder();

    void EnsureSlot(RgbSlot &s, UINT w, UINT h, bool deep);
    void Convert(RgbSlot &dst, TexViews &views, UINT slice, const AVFrame *f);
};

void VdDecoder::Init(void *externalDevice, int gpuIndex, unsigned flagBits)
{
    flags = flagBits;
    shared = (flags & VD_SHARED_OUTPUT) != 0;
    convert = shared || (flags & VD_CONVERT_RGB) != 0;

    ComPtr<IDXGIAdapter> adapterBase;
    if (externalDevice) {
        // The host's device (e.g. Diligent's D3D11 device).
        dev = static_cast<ID3D11Device *>(externalDevice);
        dev->GetImmediateContext(ctx.GetAddressOf());
        ComPtr<ID3D11VideoDevice> vdev;
        if (FAILED(dev.As(&vdev)))
            throw std::runtime_error("The D3D11 device was created without D3D11_CREATE_DEVICE_VIDEO_SUPPORT.");
        ComPtr<IDXGIDevice> dxgi;
        CheckHr(dev.As(&dxgi), "QueryInterface(IDXGIDevice)");
        CheckHr(dxgi->GetAdapter(adapterBase.GetAddressOf()), "IDXGIDevice::GetAdapter");
    } else {
        ComPtr<IDXGIFactory1> factory;
        CheckHr(CreateDXGIFactory1(IID_PPV_ARGS(&factory)), "CreateDXGIFactory1");

        ComPtr<IDXGIAdapter1> adapter;
        int hw = 0;
        for (UINT i = 0;; i++) {
            ComPtr<IDXGIAdapter1> a;
            if (factory->EnumAdapters1(i, a.GetAddressOf()) == DXGI_ERROR_NOT_FOUND) break;
            DXGI_ADAPTER_DESC1 d;
            a->GetDesc1(&d);
            if (d.Flags & DXGI_ADAPTER_FLAG_SOFTWARE) continue;
            if (hw == gpuIndex) adapter = a;
            hw++;
        }
        if (!adapter) throw std::runtime_error("No GPU with that index.");
        adapterBase = adapter;

        // VIDEO_SUPPORT is required for D3D11 video decoding on this device.
        UINT cf = D3D11_CREATE_DEVICE_VIDEO_SUPPORT | D3D11_CREATE_DEVICE_BGRA_SUPPORT;
        const D3D_FEATURE_LEVEL levels[] = { D3D_FEATURE_LEVEL_11_1, D3D_FEATURE_LEVEL_11_0 };
        D3D_FEATURE_LEVEL got;
        CheckHr(D3D11CreateDevice(adapter.Get(), D3D_DRIVER_TYPE_UNKNOWN, NULL, cf, levels, 2,
            D3D11_SDK_VERSION, dev.GetAddressOf(), &got, ctx.GetAddressOf()), "D3D11CreateDevice");
    }

    {
        DXGI_ADAPTER_DESC d;
        adapterBase->GetDesc(&d);
        char name[256] = "";
        WideCharToMultiByte(CP_UTF8, 0, d.Description, -1, name, (int)sizeof name, NULL, NULL);
        gpuName = name;
        luid = ((unsigned long long)(unsigned)d.AdapterLuid.HighPart << 32) | (unsigned long long)d.AdapterLuid.LowPart;
    }

    // FFmpeg's decoder and the host's drawing use the same immediate context: keep the runtime's own locking on.
    ComPtr<ID3D11Multithread> mt;
    if (SUCCEEDED(dev.As(&mt))) mt->SetMultithreadProtected(TRUE);

    // Hand the device to FFmpeg so every decoder shares it.
    hwdev = av_hwdevice_ctx_alloc(AV_HWDEVICE_TYPE_D3D11VA);
    if (!hwdev) throw std::runtime_error("av_hwdevice_ctx_alloc(D3D11VA) failed.");
    AVHWDeviceContext *dctxAv = (AVHWDeviceContext *)hwdev->data;
    AVD3D11VADeviceContext *d3 = (AVD3D11VADeviceContext *)dctxAv->hwctx;
    d3->device = dev.Get();
    d3->device->AddRef();   // FFmpeg releases its own reference when the context is freed
    CheckAv(av_hwdevice_ctx_init(hwdev), "av_hwdevice_ctx_init");

    // Compile the luma shader HERE, not on the first vd_read_luma. Init runs once, before the renderer exists, so nothing else is compiling. The lazy compile used to
    // run on a background thread (Auto Motion Blur's ContentMotionCache, point tracking) under this decoder's own mutex only, i.e. at the same time as the
    // renderer's CreateShader calls on the render thread: two D3DCompile calls in d3dcompiler_47.dll at once, which crashed inside the compiler at random places.
    // A failure here is not fatal: ReadLuma then falls back to compiling lazily like before.
    try {
        luma.vsBlob = CompileLumaShader("VSMain", "vs_5_0");
        luma.psBlob = CompileLumaShader("PSMain", "ps_5_0");
    } catch (const std::exception &) {
        luma.vsBlob.Reset();
        luma.psBlob.Reset();
    }

    if (!convert) return;

    // ---- YUV -> RGB pass
    CheckHr(dev->CreateDeferredContext(0, dctx.GetAddressOf()), "CreateDeferredContext");

    ComPtr<ID3DBlob> vsb = CompileShader("VSMain", "vs_5_0");
    ComPtr<ID3DBlob> psb = CompileShader("PSMain", "ps_5_0");
    CheckHr(dev->CreateVertexShader(vsb->GetBufferPointer(), vsb->GetBufferSize(), NULL, vs.GetAddressOf()), "CreateVertexShader");
    CheckHr(dev->CreatePixelShader(psb->GetBufferPointer(), psb->GetBufferSize(), NULL, ps.GetAddressOf()), "CreatePixelShader");

    D3D11_SAMPLER_DESC sm = {};
    sm.Filter = D3D11_FILTER_MIN_MAG_MIP_LINEAR;
    sm.AddressU = sm.AddressV = sm.AddressW = D3D11_TEXTURE_ADDRESS_CLAMP;
    sm.ComparisonFunc = D3D11_COMPARISON_NEVER;
    sm.MaxLOD = D3D11_FLOAT32_MAX;
    CheckHr(dev->CreateSamplerState(&sm, smp.GetAddressOf()), "CreateSamplerState");

    D3D11_RASTERIZER_DESC rd = {};
    rd.FillMode = D3D11_FILL_SOLID;
    rd.CullMode = D3D11_CULL_NONE;
    rd.DepthClipEnable = TRUE;
    CheckHr(dev->CreateRasterizerState(&rd, rs.GetAddressOf()), "CreateRasterizerState");

    // DEFAULT usage + UpdateSubresource (works on deferred contexts, no Map needed).
    D3D11_BUFFER_DESC bd = {};
    bd.ByteWidth = sizeof(Params);
    bd.Usage = D3D11_USAGE_DEFAULT;
    bd.BindFlags = D3D11_BIND_CONSTANT_BUFFER;
    CheckHr(dev->CreateBuffer(&bd, NULL, cb.GetAddressOf()), "CreateBuffer(constants)");

    if (shared) {
        ComPtr<ID3D11Device5> dev5;
        CheckHr(dev.As(&dev5), "QueryInterface(ID3D11Device5) - shared output needs Windows 10 1703+");
        CheckHr(dev5->CreateFence(0, D3D11_FENCE_FLAG_SHARED, IID_PPV_ARGS(fence.GetAddressOf())), "CreateFence");
        CheckHr(fence->CreateSharedHandle(NULL, GENERIC_ALL, NULL, &fenceHandle), "ID3D11Fence::CreateSharedHandle");
    }
}

VdDecoder::~VdDecoder()
{
    if (ctx) ctx->Flush();
    if (fenceHandle) CloseHandle(fenceHandle);
    fence.Reset();
    dctx.Reset();
    luma = LumaPass();
    if (hwdev) av_buffer_unref(&hwdev);   // clips are already gone (vd_destroy closes them first)
}

// Makes sure `s` is a w x h picture texture of the right format (8-bit or 10-bit).
void VdDecoder::EnsureSlot(RgbSlot &s, UINT w, UINT h, bool deep)
{
    const DXGI_FORMAT fmt = deep ? DXGI_FORMAT_R10G10B10A2_UNORM : DXGI_FORMAT_B8G8R8A8_UNORM;
    if (s.tex && s.w == w && s.h == h && s.format == fmt) return;
    s.Reset();

    D3D11_TEXTURE2D_DESC td = {};
    td.Width = w;
    td.Height = h;
    td.MipLevels = 1;
    td.ArraySize = 1;
    td.Format = fmt;
    td.SampleDesc.Count = 1;
    td.Usage = D3D11_USAGE_DEFAULT;
    td.BindFlags = D3D11_BIND_RENDER_TARGET | D3D11_BIND_SHADER_RESOURCE;
    if (shared) td.MiscFlags = D3D11_RESOURCE_MISC_SHARED | D3D11_RESOURCE_MISC_SHARED_NTHANDLE;
    CheckHr(dev->CreateTexture2D(&td, NULL, s.tex.GetAddressOf()), "CreateTexture2D(picture)");
    CheckHr(dev->CreateRenderTargetView(s.tex.Get(), NULL, s.rtv.GetAddressOf()), "CreateRenderTargetView(picture)");
    if (shared) {
        ComPtr<IDXGIResource1> res;
        CheckHr(s.tex.As(&res), "QueryInterface(IDXGIResource1)");
        CheckHr(res->CreateSharedHandle(NULL, DXGI_SHARED_RESOURCE_READ | DXGI_SHARED_RESOURCE_WRITE, NULL, &s.shared),
            "CreateSharedHandle(picture)");
    }
    s.w = w; s.h = h; s.format = fmt;
    s.id = nextRgbId.fetch_add(1);
}

// YUV -> RGB for one decoded frame into `dst` (already sized by EnsureSlot).
// Runs entirely on the GPU. The commands are recorded on a deferred context and executed with RestoreContextState,
// so the immediate context (which the host renders with) keeps all of its bindings.
void VdDecoder::Convert(RgbSlot &dst, TexViews &views, UINT slice, const AVFrame *f)
{
    Params p;
    MakeParams(f, views.deep, views.desc.Width, views.desc.Height, p);

    dctx->UpdateSubresource(cb.Get(), 0, NULL, &p, 0, 0);

    ID3D11RenderTargetView *target = dst.rtv.Get();
    dctx->OMSetRenderTargets(1, &target, NULL);
    D3D11_VIEWPORT vp = { 0.f, 0.f, (float)dst.w, (float)dst.h, 0.f, 1.f };
    dctx->RSSetViewports(1, &vp);
    dctx->RSSetState(rs.Get());
    dctx->IASetInputLayout(NULL);
    dctx->IASetPrimitiveTopology(D3D11_PRIMITIVE_TOPOLOGY_TRIANGLELIST);
    dctx->VSSetShader(vs.Get(), NULL, 0);
    dctx->PSSetShader(ps.Get(), NULL, 0);
    ID3D11ShaderResourceView *srvs[2] = { views.y[slice].Get(), views.c[slice].Get() };
    dctx->PSSetShaderResources(0, 2, srvs);
    ID3D11SamplerState *sampler = smp.Get();
    dctx->PSSetSamplers(0, 1, &sampler);
    ID3D11Buffer *cbuf = cb.Get();
    dctx->PSSetConstantBuffers(0, 1, &cbuf);
    dctx->Draw(3, 0);

    // Let go of the decoder surface and the render target so nothing stays bound.
    ID3D11ShaderResourceView *none[2] = { NULL, NULL };
    dctx->PSSetShaderResources(0, 2, none);
    dctx->OMSetRenderTargets(0, NULL, NULL);

    ComPtr<ID3D11CommandList> cl;
    CheckHr(dctx->FinishCommandList(FALSE, cl.GetAddressOf()), "FinishCommandList");

    ComPtr<ID3D11DeviceContext4> ctx4;
    if (shared) CheckHr(ctx.As(&ctx4), "QueryInterface(ID3D11DeviceContext4)");

    // A renderer on another queue (D3D12) may still be sampling this slot: the frame(s) it submitted since the slot was last written could
    // have read it. Make the GPU wait for the newest of them before the conversion overwrites the texture. GPU side wait: the CPU goes on.
    if (shared && consumerFence && consumerCount.load() > dst.consumerStamp)
        CheckHr(ctx4->Wait(consumerFence.Get(), consumerValue.load()), "ID3D11DeviceContext4::Wait(consumer fence)");

    ctx->ExecuteCommandList(cl.Get(), TRUE);   // TRUE: restore the immediate context's state afterwards

    if (shared) {
        dst.fenceValue = ++fenceValue;
        CheckHr(ctx4->Signal(fence.Get(), dst.fenceValue), "ID3D11DeviceContext4::Signal");
        // A signal only reaches the other device once the commands before it were submitted: without this the D3D12 queue can wait for a
        // value the D3D11 runtime is still holding back in its command buffer.
        ctx->Flush();
        dst.consumerStamp = consumerCount.load();
    }
}

// Copies a window of the luma plane of `f` to `dst` (8 bit). Runs one tiny pass on the GPU and reads back w x h bytes.
void VdDecoder::ReadLuma(const VdFrame &f, int x, int y, int w, int h, unsigned char *dst, int dstPitch)
{
    if (!f.yuv_srv_luma) throw std::runtime_error("The picture has no luma view.");
    LumaPass &L = luma;

    if (!L.dctx) {
        // L.dctx is assigned LAST: it is the "ready" mark, so a failure half way leaves the pass unbuilt and the next call builds it again
        ComPtr<ID3D11DeviceContext> deferred;
        CheckHr(dev->CreateDeferredContext(0, deferred.GetAddressOf()), "CreateDeferredContext(luma)");
        ComPtr<ID3DBlob> vsb = L.vsBlob, psb = L.psBlob;
        if (!vsb || !psb) { // the compile in Init failed: try again here (the old, lazy behaviour)
            vsb = CompileLumaShader("VSMain", "vs_5_0");
            psb = CompileLumaShader("PSMain", "ps_5_0");
        }
        CheckHr(dev->CreateVertexShader(vsb->GetBufferPointer(), vsb->GetBufferSize(), NULL, L.vs.GetAddressOf()), "CreateVertexShader(luma)");
        CheckHr(dev->CreatePixelShader(psb->GetBufferPointer(), psb->GetBufferSize(), NULL, L.ps.GetAddressOf()), "CreatePixelShader(luma)");

        D3D11_RASTERIZER_DESC rd = {};
        rd.FillMode = D3D11_FILL_SOLID;
        rd.CullMode = D3D11_CULL_NONE;
        rd.DepthClipEnable = TRUE;
        CheckHr(dev->CreateRasterizerState(&rd, L.rs.GetAddressOf()), "CreateRasterizerState(luma)");

        D3D11_BUFFER_DESC bd = {};
        bd.ByteWidth = 32;                          // two int4
        bd.Usage = D3D11_USAGE_DEFAULT;
        bd.BindFlags = D3D11_BIND_CONSTANT_BUFFER;
        CheckHr(dev->CreateBuffer(&bd, NULL, L.cb.GetAddressOf()), "CreateBuffer(luma constants)");
        L.dctx = deferred;
    }

    if (L.capW < (UINT)w || L.capH < (UINT)h) {
        const UINT cw = std::max<UINT>(L.capW, (UINT)((w + 63) / 64 * 64));
        const UINT ch = std::max<UINT>(L.capH, (UINT)((h + 63) / 64 * 64));
        L.rt.Reset(); L.rtv.Reset(); L.staging.Reset();
        L.capW = L.capH = 0;

        D3D11_TEXTURE2D_DESC td = {};
        td.Width = cw; td.Height = ch;
        td.MipLevels = 1; td.ArraySize = 1;
        td.Format = DXGI_FORMAT_R8_UNORM;
        td.SampleDesc.Count = 1;
        td.Usage = D3D11_USAGE_DEFAULT;
        td.BindFlags = D3D11_BIND_RENDER_TARGET;
        CheckHr(dev->CreateTexture2D(&td, NULL, L.rt.GetAddressOf()), "CreateTexture2D(luma target)");
        CheckHr(dev->CreateRenderTargetView(L.rt.Get(), NULL, L.rtv.GetAddressOf()), "CreateRenderTargetView(luma)");

        td.Usage = D3D11_USAGE_STAGING;
        td.BindFlags = 0;
        td.CPUAccessFlags = D3D11_CPU_ACCESS_READ;
        CheckHr(dev->CreateTexture2D(&td, NULL, L.staging.GetAddressOf()), "CreateTexture2D(luma staging)");
        L.capW = cw; L.capH = ch;
    }

    const int params[8] = { x, y, 0, 0, f.width - 1, f.height - 1, 0, 0 };
    L.dctx->UpdateSubresource(L.cb.Get(), 0, NULL, params, 0, 0);

    ID3D11RenderTargetView *target = L.rtv.Get();
    L.dctx->OMSetRenderTargets(1, &target, NULL);
    D3D11_VIEWPORT vp = { 0.f, 0.f, (float)w, (float)h, 0.f, 1.f };
    L.dctx->RSSetViewports(1, &vp);
    L.dctx->RSSetState(L.rs.Get());
    L.dctx->IASetInputLayout(NULL);
    L.dctx->IASetPrimitiveTopology(D3D11_PRIMITIVE_TOPOLOGY_TRIANGLELIST);
    L.dctx->VSSetShader(L.vs.Get(), NULL, 0);
    L.dctx->PSSetShader(L.ps.Get(), NULL, 0);
    ID3D11ShaderResourceView *srv = static_cast<ID3D11ShaderResourceView *>(f.yuv_srv_luma);
    L.dctx->PSSetShaderResources(0, 1, &srv);
    ID3D11Buffer *cbuf = L.cb.Get();
    L.dctx->PSSetConstantBuffers(0, 1, &cbuf);
    L.dctx->Draw(3, 0);

    ID3D11ShaderResourceView *none = NULL;
    L.dctx->PSSetShaderResources(0, 1, &none);
    L.dctx->OMSetRenderTargets(0, NULL, NULL);

    const D3D11_BOX box = { 0, 0, 0, (UINT)w, (UINT)h, 1 };
    L.dctx->CopySubresourceRegion(L.staging.Get(), 0, 0, 0, 0, L.rt.Get(), 0, &box);

    ComPtr<ID3D11CommandList> cl;
    CheckHr(L.dctx->FinishCommandList(FALSE, cl.GetAddressOf()), "FinishCommandList(luma)");
    ctx->ExecuteCommandList(cl.Get(), TRUE);   // TRUE: the immediate context's state is restored afterwards

    D3D11_MAPPED_SUBRESOURCE m = {};
    CheckHr(ctx->Map(L.staging.Get(), 0, D3D11_MAP_READ, 0, &m), "Map(luma staging)");   // waits for the decode, the pass and the copy
    for (int row = 0; row < h; row++)
        memcpy(dst + (size_t)row * dstPitch, (const unsigned char *)m.pData + (size_t)row * m.RowPitch, (size_t)w);
    ctx->Unmap(L.staging.Get(), 0);
}

// ---------------------------------------------------------------- clip (demux + D3D11VA decode + on-demand frames)

// Chooses D3D11VA output and builds the frame pool ourselves so that the decoder textures also
// get D3D11_BIND_SHADER_RESOURCE (the shader / the host samples them directly).
static enum AVPixelFormat GetHwFormat(AVCodecContext *ctx, const enum AVPixelFormat *fmts)
{
    for (const enum AVPixelFormat *p = fmts; *p != AV_PIX_FMT_NONE; p++) {
        if (*p != AV_PIX_FMT_D3D11) continue;

        AVBufferRef *frames = NULL;
        int r = avcodec_get_hw_frames_parameters(ctx, ctx->hw_device_ctx, AV_PIX_FMT_D3D11, &frames);
        if (r < 0) return AV_PIX_FMT_NONE;   // this GPU/driver cannot decode this stream
        AVHWFramesContext *fc = (AVHWFramesContext *)frames->data;
        AVD3D11VAFramesContext *d3 = (AVD3D11VAFramesContext *)fc->hwctx;
        d3->BindFlags |= D3D11_BIND_SHADER_RESOURCE;
        r = av_hwframe_ctx_init(frames);
        if (r < 0) { av_buffer_unref(&frames); return AV_PIX_FMT_NONE; }
        ctx->hw_frames_ctx = frames;   // FFmpeg unrefs the previous one itself before calling us
        return AV_PIX_FMT_D3D11;
    }
    return AV_PIX_FMT_NONE;              // D3D11VA not offered for this codec/profile
}

struct VdClip {
    VdDecoder *owner = NULL;

    AVFormatContext *fmt = NULL;
    AVCodecContext *cc = NULL;
    AVPacket *pkt = NULL;
    AVStream *st = NULL;
    int vi = -1;
    int64_t startTs = 0;
    double period = 1.0 / 60.0;          // seconds per frame
    double duration = 0.0;
    double lastSec = 0.0;
    bool eof = false, draining = false;
    bool intra = false;                  // every packet is a keyframe
    bool lumaOnly = false;               // set by vd_read_luma while it decodes: the RGB conversion is skipped (only the luma window is wanted)

    AVFrame *work = NULL;                // decoder output
    AVFrame *hold = NULL;                // last frame seen while decoding toward the wanted time
    double holdSec = 0.0;
    double curSec = 0.0;                 // timestamp of the last decoded frame
    bool haveCur = false;                // curSec valid: the decoder sits right after that frame
    double msPerFrame = 2.0;             // running average of one decode step (informational)

    // The pictures handed to the host. Each slot pins its decoder surface (so the decoder cannot overwrite it)
    // and owns the matching converted RGB texture. The newest picture is ring[cur].
    AVFrame *ring[VD_FRAME_RING] = {};
    RgbSlot rgb[VD_FRAME_RING];
    double ringSec[VD_FRAME_RING] = {};
    int cur = -1;

    TexViews views;

    ~VdClip() { Close(); }

    void Open(VdDecoder *d, const char *path, VdClipInfo *info);
    void Close();
    bool NextFrame(AVFrame *out, double *sec);
    void Seek(double sec);
    double ReSeekFrames(double sec) const;
    void GetFrame(double seconds, VdFrame *out);

private:
    void Place(AVFrame *src, double sec);
    void Fill(VdFrame *out);
    int64_t SecToTs(double sec) const { return (int64_t)llround(sec / av_q2d(st->time_base)) + startTs; }
    int Margin() const
    {
        int d = std::max(st->codecpar->video_delay, cc->has_b_frames);
        return std::min(8, std::max(2, d + 2));
    }
    // All-intra: no look-back margin. Aim just past the wanted frame so "keyframe at or before" lands on it.
    // Otherwise back off by the reorder margin (B-frames / open GOP).
    double SeekPoint(double sec) const
    {
        if (intra) return sec + 0.45 * period;
        return std::max(0.0, sec - Margin() * period);
    }
};

void VdClip::Open(VdDecoder *d, const char *path, VdClipInfo *info)
{
    owner = d;
    CheckAv(avformat_open_input(&fmt, path, NULL, NULL), "Open input");
    CheckAv(avformat_find_stream_info(fmt, NULL), "Find stream info");
    vi = av_find_best_stream(fmt, AVMEDIA_TYPE_VIDEO, -1, -1, NULL, 0);
    CheckAv(vi, "Find video stream");
    st = fmt->streams[vi];

    const AVCodec *codec = avcodec_find_decoder(st->codecpar->codec_id);
    if (st->codecpar->codec_id == AV_CODEC_ID_AV1) {
        const AVCodec *nativeAv1 = avcodec_find_decoder_by_name("av1");   // the default AV1 decoder is software (dav1d)
        if (nativeAv1) codec = nativeAv1;
    }
    if (!codec) throw std::runtime_error("No decoder for this codec.");

    cc = avcodec_alloc_context3(codec);
    if (!cc) throw std::runtime_error("avcodec_alloc_context3 failed.");
    CheckAv(avcodec_parameters_to_context(cc, st->codecpar), "avcodec_parameters_to_context");
    cc->hw_device_ctx = av_buffer_ref(d->hwdev);
    cc->get_format = GetHwFormat;
    cc->extra_hw_frames = 8 + VD_FRAME_RING;   // headroom: every ring slot and the held frame each pin one surface
    cc->thread_count = 1;                      // all D3D11 work stays on the calling thread
    CheckAv(avcodec_open2(cc, codec, NULL), "Open decoder (D3D11VA)");

    pkt = av_packet_alloc();
    work = av_frame_alloc();
    hold = av_frame_alloc();
    for (int i = 0; i < VD_FRAME_RING; i++) ring[i] = av_frame_alloc();
    bool ok = pkt && work && hold;
    for (int i = 0; i < VD_FRAME_RING; i++) ok = ok && ring[i];
    if (!ok) throw std::runtime_error("Out of memory.");

    AVRational fr = st->avg_frame_rate.num ? st->avg_frame_rate : st->r_frame_rate;
    period = fr.num ? (double)fr.den / (double)fr.num : 1.0 / 60.0;
    startTs = st->start_time != AV_NOPTS_VALUE ? st->start_time : 0;

    if (st->duration != AV_NOPTS_VALUE) duration = (double)st->duration * av_q2d(st->time_base);
    else if (fmt->duration != AV_NOPTS_VALUE) duration = (double)fmt->duration / (double)AV_TIME_BASE;

    int n = avformat_index_get_entries_count(st);
    intra = n > 1;
    for (int i = 0; i < n && intra; i++) {
        const AVIndexEntry *e = avformat_index_get_entry(st, i);
        if (!e || !(e->flags & AVINDEX_KEYFRAME)) intra = false;
    }

    if (info) {
        info->width = cc->width;
        info->height = cc->height;
        info->fps = 1.0 / period;
        info->duration = duration;
        info->frame_count = (int)llround(duration / period);
        info->all_intra = intra ? 1 : 0;
    }
}

void VdClip::Close()
{
    // Make sure the GPU is done with the pictures before their surfaces / textures go away.
    if (owner && owner->ctx) owner->ctx->Flush();
    // Frames first: they hold decoder surfaces.
    for (int i = 0; i < VD_FRAME_RING; i++) if (ring[i]) av_frame_free(&ring[i]);
    if (hold) av_frame_free(&hold);
    if (work) av_frame_free(&work);
    for (int i = 0; i < VD_FRAME_RING; i++) rgb[i].Reset();
    views = TexViews();
    if (pkt) av_packet_free(&pkt);
    if (cc) avcodec_free_context(&cc);
    if (fmt) avformat_close_input(&fmt);
    cur = -1;
}

// Next frame in presentation order into `out`. False at the end of the stream.
bool VdClip::NextFrame(AVFrame *out, double *sec)
{
    for (;;) {
        if (eof) return false;
        int r = avcodec_receive_frame(cc, out);
        if (r == 0) {
            int64_t ts = out->best_effort_timestamp;
            if (ts == AV_NOPTS_VALUE) ts = out->pts;
            lastSec = ts != AV_NOPTS_VALUE ? (double)(ts - startTs) * av_q2d(st->time_base) : lastSec + period;
            *sec = lastSec;
            return true;
        }
        if (r == AVERROR_EOF) { eof = true; return false; }
        if (r != AVERROR(EAGAIN)) CheckAv(r, "Decode");

        if (draining) { eof = true; return false; }
        int rr = av_read_frame(fmt, pkt);
        if (rr < 0) {                        // end of file (or read error): flush the decoder
            avcodec_send_packet(cc, NULL);
            draining = true;
            continue;
        }
        if (pkt->stream_index == vi) {
            int s = avcodec_send_packet(cc, pkt);
            if (s < 0 && s != AVERROR(EAGAIN) && s != AVERROR_INVALIDDATA) {
                av_packet_unref(pkt);
                CheckAv(s, "Send packet");
            }
        }
        av_packet_unref(pkt);
    }
}

// Repositions at the keyframe at or before `sec` (see SeekPoint) and resets the decoder.
void VdClip::Seek(double sec)
{
    CheckAv(av_seek_frame(fmt, vi, SecToTs(SeekPoint(sec)), AVSEEK_FLAG_BACKWARD), "Seek");
    avcodec_flush_buffers(cc);
    eof = draining = false;
    lastSec = sec;
}

// Frames the decoder has to run through after a re-seek to reach `sec`; compared with decoding on from the current position.
double VdClip::ReSeekFrames(double sec) const
{
    if (intra) return 1.5;   // all-intra: a restart costs one decode, so only "the very next frame" is cheaper by decoding on
    int i = av_index_search_timestamp(st, SecToTs(SeekPoint(sec)), AVSEEK_FLAG_BACKWARD);
    const AVIndexEntry *e = i >= 0 ? avformat_index_get_entry(st, i) : NULL;
    if (!e) return 60.0;     // no index (fragmented / streamed file): assume an average GOP
    double kf = (double)(e->timestamp - startTs) * av_q2d(st->time_base);
    return std::max(0.0, sec - kf) / period + 3.0;
}

// Takes `src` as the newest picture: moves it into the next ring slot (releasing the oldest) and converts it if asked.
// On a failed conversion the slot is left empty and the exception propagates (the picture is dropped).
void VdClip::Place(AVFrame *src, double sec)
{
    const int next = (cur + 1) % VD_FRAME_RING;
    av_frame_unref(ring[next]);
    av_frame_move_ref(ring[next], src);
    ringSec[next] = sec;
    cur = next;

    ID3D11Texture2D *tex = reinterpret_cast<ID3D11Texture2D *>(ring[next]->data[0]);
    UINT slice = (UINT)(uintptr_t)ring[next]->data[1];
    views.Ensure(owner->dev.Get(), tex, slice);   // also validates the surface format

    if (owner->convert && !lumaOnly) {
        owner->EnsureSlot(rgb[next], (UINT)ring[next]->width, (UINT)ring[next]->height, views.deep);
        owner->Convert(rgb[next], views, slice, ring[next]);
    }
}

void VdClip::Fill(VdFrame *out)
{
    const AVFrame *f = ring[cur];
    ID3D11Texture2D *tex = reinterpret_cast<ID3D11Texture2D *>(f->data[0]);
    UINT slice = (UINT)(uintptr_t)f->data[1];
    views.Ensure(owner->dev.Get(), tex, slice);

    VdFrame o = {};
    o.pts = ringSec[cur];
    o.width = f->width;
    o.height = f->height;
    double dw = f->width;
    if (f->sample_aspect_ratio.num > 0 && f->sample_aspect_ratio.den > 0)
        dw = dw * f->sample_aspect_ratio.num / f->sample_aspect_ratio.den;
    o.display_aspect = dw / (double)f->height;

    if (owner->convert && !lumaOnly) {
        o.rgb_texture = rgb[cur].tex.Get();
        o.rgb_dxgi_format = (int)rgb[cur].format;
        o.rgb_shared_handle = rgb[cur].shared;
        o.fence_value = rgb[cur].fenceValue;
        o.rgb_id = rgb[cur].id;
    }

    o.yuv_format = views.deep ? VD_YUV_P010 : VD_YUV_NV12;
    o.yuv_texture = tex;
    o.yuv_slice = slice;
    o.yuv_tex_width = views.desc.Width;
    o.yuv_tex_height = views.desc.Height;
    o.yuv_srv_luma = views.y[slice].Get();
    o.yuv_srv_chroma = views.c[slice].Get();
    MakeParams(f, views.deep, views.desc.Width, views.desc.Height, o.color);
    *out = o;
}

// Decodes the picture shown at `seconds` (frame accurate, on demand, no frame cache) and fills *out.
void VdClip::GetFrame(double seconds, VdFrame *out)
{
    const double last = std::max(0.0, duration - period);
    const double target = std::min(std::max(seconds, 0.0), last);

    // Already on that picture: hand it out again.
    if (cur >= 0 && haveCur && ring[cur]->data[0] && std::fabs(target - ringSec[cur]) < 0.5 * period) {
        Fill(out);
        return;
    }

    auto reachableByDecoding = [&](double t) {
        return haveCur && !eof && t >= curSec && (t - curSec) / period <= ReSeekFrames(t);
    };

    if (!reachableByDecoding(target)) {
        Seek(target);
        haveCur = false;   // decoder position unknown until a frame comes out
    }

    av_frame_unref(hold);
    bool got = false;
    try {
        for (;;) {
            double t;
            LARGE_INTEGER a, b, f;
            QueryPerformanceCounter(&a);
            if (!NextFrame(work, &t)) break;
            QueryPerformanceCounter(&b);
            QueryPerformanceFrequency(&f);
            msPerFrame = 0.9 * msPerFrame + 0.1 * 1000.0 * (double)(b.QuadPart - a.QuadPart) / (double)f.QuadPart;
            curSec = t;
            haveCur = true;
            if (t >= target - 0.5 * period) {
                Place(work, t);
                got = true;
                break;
            }
            av_frame_unref(hold);
            av_frame_move_ref(hold, work);
            holdSec = t;
        }
        if (!got && hold->data[0]) {             // target beyond the last decodable frame: show the last one
            Place(hold, holdSec);
            got = true;
        }
    } catch (...) {
        haveCur = false;   // decoder state is unknown after an error: the next call re-seeks
        av_frame_unref(hold);
        throw;
    }
    av_frame_unref(hold);
    if (!got) {
        haveCur = false;
        throw std::runtime_error("The decoder produced no picture at this time.");
    }

    Fill(out);
}

// ---------------------------------------------------------------- C API

extern "C" {

VD_API VdDecoder *vd_create(void *d3d11_device, int gpu_index, unsigned flags)
{
    try {
        std::unique_ptr<VdDecoder> d(new VdDecoder());
        d->Init(d3d11_device, gpu_index, flags);
        return d.release();
    } catch (const std::exception &e) {
        g_error = e.what();
        return NULL;
    }
}

VD_API void vd_destroy(VdDecoder *d)
{
    if (!d) return;
    {
        std::lock_guard<std::mutex> lk(d->mu);
        std::vector<VdClip *> clips;
        clips.swap(d->clips);
        for (VdClip *c : clips) delete c;
    }
    delete d;
}

VD_API void *vd_d3d11_device(VdDecoder *d) { return d ? d->dev.Get() : NULL; }

VD_API const char *vd_gpu_name(VdDecoder *d) { return d ? d->gpuName.c_str() : ""; }

VD_API void *vd_shared_fence_handle(VdDecoder *d) { return d ? d->fenceHandle : NULL; }

VD_API VdClip *vd_open(VdDecoder *d, const char *path_utf8, VdClipInfo *info)
{
    if (!d || !path_utf8) { g_error = "vd_open: null argument."; return NULL; }
    std::lock_guard<std::mutex> lk(d->mu);
    std::unique_ptr<VdClip> c(new VdClip());
    try {
        c->Open(d, path_utf8, info);
    } catch (const std::exception &e) {
        g_error = std::string(path_utf8) + ": " + e.what();
        return NULL;                         // ~VdClip frees whatever was opened
    }
    d->clips.push_back(c.get());
    return c.release();
}

VD_API void vd_close(VdClip *c)
{
    if (!c) return;
    VdDecoder *d = c->owner;
    std::lock_guard<std::mutex> lk(d->mu);
    auto it = std::find(d->clips.begin(), d->clips.end(), c);
    if (it == d->clips.end()) return;        // not one of ours (note: after vd_destroy `c` is dangling, so callers must not get here)
    d->clips.erase(it);
    delete c;
}

VD_API int vd_get_frame(VdDecoder *d, VdClip *c, double seconds, VdFrame *out)
{
    if (!d || !c || !out) { g_error = "vd_get_frame: null argument."; return -1; }
    std::lock_guard<std::mutex> lk(d->mu);
    try {
        if (c->owner != d) throw std::runtime_error("The clip belongs to another decoder.");
        c->GetFrame(seconds, out);
        return 0;
    } catch (const std::exception &e) {
        g_error = e.what();
        return -1;
    }
}

VD_API int vd_read_luma(VdDecoder *d, VdClip *c, double seconds, int x, int y, int w, int h, unsigned char *dst, int dst_pitch, double *pts_out)
{
    if (!d || !c || !dst) { g_error = "vd_read_luma: null argument."; return -1; }
    if (w < 1 || h < 1 || w > 2048 || h > 2048 || dst_pitch < w) { g_error = "vd_read_luma: bad window size."; return -1; }
    std::lock_guard<std::mutex> lk(d->mu);
    try {
        if (c->owner != d) throw std::runtime_error("The clip belongs to another decoder.");
        VdFrame f = {};
        // Analysis only needs luma: skip the full-frame YUV->RGB pass (and its shared textures / fence) for this decode.
        struct LumaOnlyScope {
            VdClip *c;
            explicit LumaOnlyScope(VdClip *clip) : c(clip) { c->lumaOnly = true; }
            ~LumaOnlyScope() { c->lumaOnly = false; }
        } scope(c);
        c->GetFrame(seconds, &f);
        d->ReadLuma(f, x, y, w, h, dst, dst_pitch);
        if (pts_out) *pts_out = f.pts;
        // This picture has no RGB texture: make sure a later vd_get_frame of the same time decodes it again instead of reusing it.
        c->cur = -1;
        return 0;
    } catch (const std::exception &e) {
        g_error = e.what();
        return -1;
    }
}

VD_API unsigned long long vd_adapter_luid(VdDecoder *d)
{
    return d ? d->luid : 0;
}

VD_API int vd_set_consumer_fence(VdDecoder *d, void *shared_fence_handle)
{
    if (!d || !shared_fence_handle) { g_error = "vd_set_consumer_fence: null argument."; return -1; }
    std::lock_guard<std::mutex> lk(d->mu);
    try {
        if (!d->shared) throw std::runtime_error("The decoder was not created with VD_SHARED_OUTPUT.");
        ComPtr<ID3D11Device5> dev5;
        CheckHr(d->dev.As(&dev5), "QueryInterface(ID3D11Device5)");
        ComPtr<ID3D11Fence> f;
        CheckHr(dev5->OpenSharedFence((HANDLE)shared_fence_handle, IID_PPV_ARGS(f.GetAddressOf())), "ID3D11Device5::OpenSharedFence(consumer fence)");
        d->consumerFence = f;
        return 0;
    } catch (const std::exception &e) {
        g_error = e.what();
        return -1;
    }
}

VD_API void vd_consumer_submitted(VdDecoder *d, unsigned long long fence_value)
{
    if (!d) return;
    unsigned long long cur = d->consumerValue.load();
    while (fence_value > cur && !d->consumerValue.compare_exchange_weak(cur, fence_value)) {}
    d->consumerCount.fetch_add(1);
}

VD_API void *vd_texture_create(VdDecoder *d, int width, int height, int levels, const void *const *pixels, const int *row_pitches)
{
    if (!d || !pixels || !row_pitches || width <= 0 || height <= 0 || levels < 1 || levels > 16) {
        g_error = "vd_texture_create: bad argument.";
        return NULL;
    }
    try {
        if (width > D3D11_REQ_TEXTURE2D_U_OR_V_DIMENSION || height > D3D11_REQ_TEXTURE2D_U_OR_V_DIMENSION)
            throw std::runtime_error("The image is larger than the GPU's maximum texture size.");

        D3D11_TEXTURE2D_DESC td = {};
        td.Width = (UINT)width;
        td.Height = (UINT)height;
        td.MipLevels = (UINT)levels;
        td.ArraySize = 1;
        td.Format = DXGI_FORMAT_B8G8R8A8_UNORM;
        td.SampleDesc.Count = 1;
        td.Usage = D3D11_USAGE_DEFAULT;
        td.BindFlags = D3D11_BIND_RENDER_TARGET | D3D11_BIND_SHADER_RESOURCE;   // same as the pictures of vd_get_frame

        std::vector<D3D11_SUBRESOURCE_DATA> sd((size_t)levels);
        for (int i = 0; i < levels; i++) {
            if (!pixels[i] || row_pitches[i] <= 0) throw std::runtime_error("vd_texture_create: a mip level has no pixels.");
            sd[(size_t)i].pSysMem = pixels[i];
            sd[(size_t)i].SysMemPitch = (UINT)row_pitches[i];
        }

        ComPtr<ID3D11Texture2D> tex;
        CheckHr(d->dev->CreateTexture2D(&td, sd.data(), tex.GetAddressOf()), "CreateTexture2D(image)");
        return tex.Detach();
    } catch (const std::exception &e) {
        g_error = e.what();
        return NULL;
    }
}

VD_API void vd_texture_release(void *texture)
{
    if (texture) static_cast<ID3D11Texture2D *>(texture)->Release();
}

VD_API const char *vd_last_error(void) { return g_error.c_str(); }

}  // extern "C"
