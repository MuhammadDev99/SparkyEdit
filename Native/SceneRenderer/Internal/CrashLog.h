// CrashLog.h: crash diagnostics and the guards around every native entry point. The handler and the log live in Diagnostics/CrashLog.cpp.
#pragma once
#include "Internal/Common.h"
#include <mutex>

// ---------------------------------------------------------------- crash diagnostics (SceneRenderer_crash.log in the working directory)
// A first chance access violation inside a native call of this DLL is written to the log with the module + offset of every frame (who crashed: SceneRenderer, the
// Diligent D3D12 engine, d3d12 / dxgi, or the GPU driver), the stage the frame was in, and the ray tracing state. A removed / hung GPU device is detected after
// every frame (and DRED is switched on, so the log also says WHICH GPU operation hung or faulted); the renderer then stops drawing instead of crashing.
// SPARKYEDIT_CRASHLOG=0 switches it all off, SPARKYEDIT_DRED=0 only DRED.
// The stage is PER THREAD: with several renderers on several threads one global string named a stage of a different thread than the one that crashed.
extern thread_local const char* volatile g_stage;
extern char                 g_ctxBuf[2048]; // the last RtDiag, copied so the crash handler never touches a std::string
extern thread_local int     g_nativeDepth;
#ifdef _WIN32
extern volatile LONG        g_crashLogs;
#else
extern volatile long        g_crashLogs;
#endif
extern volatile bool        g_deviceLost; // set when any renderer saw the GPU device removed: calls that create GPU objects then do nothing

// Every renderer of the process shares ONE Diligent immediate context (g_d12.Ctx), which is not thread safe: creating a renderer, destroying one, a frame, a texture upload
// and the readback must never overlap. The host serialises most of it with DiligentRenderer.GpuGate; this lock makes the DLL safe on its own. It is always the innermost
// lock (nothing in the DLL calls back into the host), so it cannot take part in a deadlock. Recursive: an entry point may call another one.
inline std::recursive_mutex& CtxMutex()
{
    static std::recursive_mutex m;
    return m;
}
struct CtxLock
{
    std::lock_guard<std::recursive_mutex> Guard{CtxMutex()};
};

void CrashLogf(const char* fmt, ...);

// Deep diagnostics (Diagnostics/CrashLog.cpp). All of it ends up in SceneRenderer_crash.log by itself:
//  - DiagCompileBegin/End: every shader compile of this DLL is recorded (thread, name, source hash, time); a crash lists the recent ones, and two compiles at the same time are noted at once.
//  - DiagHeapCheck: HeapValidate of every process heap. Run before and after every shader compile (SPARKYEDIT_HEAPCHECK=0 off, 1 = shader compiles (default), 2 = also once a second
//    around SR_EndFrame). A failure is logged with the last point that was still clean, which brackets where the memory was damaged.
//  - at a crash: all other threads' stacks, the loaded modules with their full paths, memory behind the registers, a stack scan, FP state, heap state (see DeepDump).
int  DiagCompileBegin(const char* name, const char* source, bool dxc);
void DiagCompileEnd(int slot);
void DiagHeapCheck(const char* where, bool force);
bool DiagHeapFrameDue(); // true about once a second when SPARKYEDIT_HEAPCHECK >= 2
void InstallCrashDiagnostics();
#ifdef _WIN32
void DumpDred(ID3D12Device* dev);
#endif

// Runs f; a C++ exception must never leave the DLL (the .NET runtime cannot unwind it and the process dies with a bogus access violation in coreclr)
template <class F>
void GuardedCall(const char* what, F&& f)
{
    try
    {
        f();
    }
    catch (const std::exception& e)
    {
        CrashLogf("==== C++ EXCEPTION in %s: %s (stage '%s') ====", what, e.what(), g_stage ? g_stage : "?");
        CrashLogf("  state: %s", g_ctxBuf);
    }
    catch (...)
    {
        CrashLogf("==== unknown C++ EXCEPTION in %s (stage '%s') ====", what, g_stage ? g_stage : "?");
        CrashLogf("  state: %s", g_ctxBuf);
    }
}

// Present on a GPU that was just removed can fault inside the graphics engine or the driver before GetDeviceRemovedReason says so: catch that, it is a lost device.
template <class SwapPtr>
inline bool SafePresent(SwapPtr* sc, Uint32 interval)
{
#ifdef _WIN32
    __try
    {
        sc->Present(interval);
        return true;
    }
    __except (GetExceptionCode() == EXCEPTION_ACCESS_VIOLATION ? EXCEPTION_EXECUTE_HANDLER : EXCEPTION_CONTINUE_SEARCH)
    {
        return false;
    }
#else
    try
    {
        sc->Present(interval);
        return true;
    }
    catch (...)
    {
        return false;
    }
#endif
}

// Marks a native entry point: faults inside it are logged, and the stage names say how far a frame got.
struct NativeScope
{
    const char* Prev;
    explicit NativeScope(const char* what)
    {
        Prev    = g_stage;
        g_stage = what;
        ++g_nativeDepth;
    }
    ~NativeScope()
    {
        --g_nativeDepth;
        g_stage = Prev;
    }
};
