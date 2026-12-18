// Common.h: platform macros, third party includes and the few constants / helpers every module uses. No state.
#pragma once

#ifdef _WIN32
#    ifndef NOMINMAX
#        define NOMINMAX
#    endif
#    include <Windows.h>
#    ifndef PLATFORM_WIN32
#        define PLATFORM_WIN32 1
#    endif
#    ifndef D3D11_SUPPORTED
#        define D3D11_SUPPORTED 1
#    endif
#    ifndef D3D12_SUPPORTED
#        define D3D12_SUPPORTED 1
#    endif
#else
#    ifndef PLATFORM_LINUX
#        define PLATFORM_LINUX 1
#    endif
#    ifndef VULKAN_SUPPORTED
#        define VULKAN_SUPPORTED 1
#    endif
#endif

#include <algorithm>
#include <chrono>
#include <cmath>
#include <cstdarg>
#include <cstdio>
#include <cstdlib>
#include <cstring>
#include <deque>
#include <exception>
#include <memory>
#include <string>
#include <unordered_map>
#include <vector>

#include <atomic>
#include <cstdint>
#ifdef _WIN32
#    include <d3d11_4.h> // ID3D11Device / ID3D11Texture2D / ID3D11Multithread (shared-device path)
#    include <d3d12.h>   // ID3D12Device / ID3D12Fence / ID3D12CommandQueue (D3D12 path: decoder pictures imported through NT shared handles)
#    include <wrl/client.h>

#    include "Graphics/GraphicsEngineD3D11/interface/EngineFactoryD3D11.h"
#    include "Graphics/GraphicsEngineD3D11/interface/RenderDeviceD3D11.h"
#    include "Graphics/GraphicsEngineD3D12/interface/EngineFactoryD3D12.h"
#    include "Graphics/GraphicsEngineD3D12/interface/RenderDeviceD3D12.h"
#    include "Graphics/GraphicsEngineD3D12/interface/CommandQueueD3D12.h"
#else
#    include <strings.h>
#    include <vulkan/vulkan.h>
#    include "Graphics/GraphicsEngineVulkan/interface/EngineFactoryVk.h"
#    include "Graphics/GraphicsEngineVulkan/interface/RenderDeviceVk.h"
#    include "Graphics/GraphicsEngineVulkan/interface/SwapChainVk.h"

#    ifndef _stricmp
#        define _stricmp strcasecmp
#    endif
using DWORD = unsigned long;
inline void OutputDebugStringA(const char* s)
{
    if (s)
        std::fputs(s, stderr);
}
inline DWORD GetEnvironmentVariableA(const char* name, char* buf, DWORD size)
{
    const char* v = std::getenv(name);
    if (!v)
        return 0;
    const size_t len = std::strlen(v);
    if (len >= size)
        return (DWORD)(len + 1);
    std::memcpy(buf, v, len + 1);
    return (DWORD)len;
}
inline int fopen_s(FILE** f, const char* path, const char* mode)
{
    if (!f)
        return 22;
    *f = std::fopen(path, mode);
    return *f ? 0 : 2;
}
#endif
#include "Graphics/GraphicsEngine/interface/RenderDevice.h"
#include "Graphics/GraphicsEngine/interface/DeviceContext.h"
#include "Graphics/GraphicsEngine/interface/SwapChain.h"
#include "Graphics/GraphicsTools/interface/MapHelper.hpp"
#include "Common/interface/RefCntAutoPtr.hpp"

#include "SceneRenderer.h"
#include "SceneMath.h"
#include "RtShadows.h"
#include "ShadowPerf.h"

using namespace Diligent;

// Keep in sync with ScenePolicy.CanvasWorldHeight on the C# side
constexpr float kCanvasWorldHeight = 2.0f;

// Reads an integer environment variable (the SPARKYEDIT_* switches).
inline Uint32 GetEnvInt(const char* name, int fallback)
{
#ifdef _WIN32
    char  buf[32] = {};
    DWORD n       = GetEnvironmentVariableA(name, buf, (DWORD)sizeof(buf));
    if (n == 0 || n >= sizeof(buf))
        return (Uint32)fallback;
    return (Uint32)std::atoi(buf);
#else
    const char* v = std::getenv(name);
    if (!v || !*v)
        return (Uint32)fallback;
    return (Uint32)std::atoi(v);
#endif
}

// Async shader compilation on the device is OPT-IN (SPARKYEDIT_FX_ASYNC_DEVICE=1): it crashes inside Diligent / d3dcompiler when several compiles overlap. Setting Features.AsyncShaderCompilation
// = DISABLED is NOT enough with this Diligent build: the log still said "effect pipelines compile asynchronously" and worker threads were compiling. The worker thread count is what really decides, so
// it is set to 0 as well. (Detection idiom: compiles whether or not this Diligent version has the member.)
template <class CI>
inline auto SparkySetAsyncThreads(CI& ci, Uint32 n, int) -> decltype(ci.NumAsyncShaderCompilationThreads = n, void())
{
    ci.NumAsyncShaderCompilationThreads = n;
}
template <class CI>
inline void SparkySetAsyncThreads(CI&, Uint32, long) {}
template <class CI>
inline void SparkyConfigureAsyncCompile(CI& ci)
{
    const bool on = GetEnvInt("SPARKYEDIT_FX_ASYNC_DEVICE", 0) != 0;
    ci.Features.AsyncShaderCompilation = on ? DEVICE_FEATURE_STATE_OPTIONAL : DEVICE_FEATURE_STATE_DISABLED;
    if (!on)
        SparkySetAsyncThreads(ci, 0u, 0);
}
