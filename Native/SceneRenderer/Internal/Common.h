// Common.h: platform macros, third party includes and the few constants / helpers every module uses. No state.
#pragma once

#ifndef NOMINMAX
#    define NOMINMAX
#endif
#include <Windows.h>

#ifndef PLATFORM_WIN32
#    define PLATFORM_WIN32 1
#endif
#ifndef D3D11_SUPPORTED
#    define D3D11_SUPPORTED 1
#endif
#ifndef D3D12_SUPPORTED
#    define D3D12_SUPPORTED 1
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
#include <d3d11_4.h> // ID3D11Device / ID3D11Texture2D / ID3D11Multithread (shared-device path)
#include <d3d12.h>   // ID3D12Device / ID3D12Fence / ID3D12CommandQueue (D3D12 path: decoder pictures imported through NT shared handles)
#include <wrl/client.h>

#include "Graphics/GraphicsEngineD3D11/interface/EngineFactoryD3D11.h"
#include "Graphics/GraphicsEngineD3D11/interface/RenderDeviceD3D11.h"
#include "Graphics/GraphicsEngineD3D12/interface/EngineFactoryD3D12.h"
#include "Graphics/GraphicsEngineD3D12/interface/RenderDeviceD3D12.h"
#include "Graphics/GraphicsEngineD3D12/interface/CommandQueueD3D12.h"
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
    char  buf[32] = {};
    DWORD n       = GetEnvironmentVariableA(name, buf, (DWORD)sizeof(buf));
    if (n == 0 || n >= sizeof(buf))
        return (Uint32)fallback;
    return (Uint32)std::atoi(buf);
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
